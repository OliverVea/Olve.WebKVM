using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Olve.Results;
using Olve.WebKVM.DeviceLink;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Devices;

/// <summary>
/// One device's WebSocket on <c>/device/link</c>: one JSON message per text frame each way, numbered 1, 2, 3 … per side.
/// An answer (<c>replyTo</c>) goes to whoever sent what it answers; anything else to <see cref="OnMessage"/>. The last
/// <c>state</c> is kept, so a driver that subscribes later starts from it. One send at a time, text and binary alike.
/// A message that isn't JSON or doesn't fit the contract closes the socket (1007); one of a type this service doesn't
/// know is logged and ignored.
/// </summary>
public sealed class DeviceSession(WebSocket socket, TimeProvider time, ILogger logger)
{
    public const string SubProtocol = "webkvm-device.1";
    public const int Protocol = 1;
    public const int MaxMessageBytes = 256 * 1024;

    /// <summary>How long a closing socket has to answer the close before it is dropped.</summary>
    public static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> DeviceTypes = [.. DeviceLinkJsonContext.Default.DeviceMessage.PolymorphismOptions!.DerivedTypes
        .Select(t => (string)t.TypeDiscriminator!)];

    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Lock _lock = new();
    private readonly Dictionary<uint, Channel<DeviceMessage>> _answers = [];
    private readonly List<Channel<DriverEvent>> _subscribers = [];
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _lastId;
    private StateReport? _state;
    private bool _ended;
    private bool _closeSent;

    /// <summary>The device's <c>hello</c>, once <see cref="ReceiveHelloAsync"/> read it.</summary>
    public Hello? Hello { get; private set; }

    /// <summary>Gets every message that isn't an answer someone waits for. Set before <see cref="RunAsync"/>, or swapped while it runs.</summary>
    public Func<DeviceMessage, Task>? OnMessage { get; set; }

    /// <summary>Completes once the socket is gone.</summary>
    public Task Closed => _closed.Task;

    /// <summary>The first message, which must be <c>hello</c>, within <paramref name="timeout"/>; null, the socket closed, otherwise.</summary>
    public async Task<Hello?> ReceiveHelloAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            var frame = await ReceiveFrameAsync(linked.Token);
            if (frame is null)
            {
                End();
                return null;
            }

            if (await ReadAsync(frame) is Hello hello)
            {
                Hello = hello;
                return hello;
            }

            await CloseAsync(WebSocketCloseStatus.PolicyViolation, "hello first");
            End();
            return null;
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException)
        {
            logger.LogInformation("A device socket closed before its hello: {Reason}", timer.IsCancellationRequested ? "none within the timeout" : exception.Message);
            socket.Abort();
            End();
            return null;
        }
    }

    /// <summary>Reads messages until the socket closes; then every waiting answer and subscriber ends.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await ReceiveFrameAsync(cancellationToken) is { } frame)
            {
                var message = await ReadAsync(frame);
                if (message is null)
                {
                    if (_ended || _closeSent)
                    {
                        break;
                    }

                    continue;
                }

                await DispatchAsync(message);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException)
        {
            logger.LogDebug(exception, "A device socket dropped.");
        }
        finally
        {
            End();
        }
    }

    /// <summary>Sends a message, numbered by <paramref name="create"/>'s argument; returns its id.</summary>
    public async Task<uint> SendAsync(Func<uint, ServiceMessage> create, CancellationToken cancellationToken) =>
        (await SendAsync(create, expectsAnswers: false, cancellationToken)).Id;

    /// <summary>Sends a message and waits up to <paramref name="timeout"/> for its answer.</summary>
    public async Task<Result<DeviceMessage>> RequestAsync(Func<uint, ServiceMessage> create, TimeSpan timeout, CancellationToken cancellationToken)
    {
        uint id;
        ChannelReader<DeviceMessage> answers;
        try
        {
            (id, answers) = await SendAsync(create, expectsAnswers: true, cancellationToken);
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            return new ResultProblem("its link closed.");
        }

        try
        {
            return await NextAnswerAsync(answers, timeout, cancellationToken) is { } answer
                ? answer
                : new ResultProblem("no answer within {0} s.", timeout.TotalSeconds);
        }
        catch (ChannelClosedException)
        {
            return new ResultProblem("its link closed.");
        }
        finally
        {
            ForgetAnswers(id);
        }
    }

    /// <summary>
    /// Sends a message that gets several answers (a <c>firmware</c> offer: <c>ack</c>, then <c>firmware-progress</c>);
    /// they arrive on the reader until <see cref="ForgetAnswers"/>, which the caller owes.
    /// </summary>
    public Task<(uint Id, ChannelReader<DeviceMessage> Answers)> SendExpectingAnswersAsync(Func<uint, ServiceMessage> create, CancellationToken cancellationToken) =>
        SendAsync(create, expectsAnswers: true, cancellationToken);

    /// <summary>The next answer within <paramref name="timeout"/>, or null; throws <see cref="ChannelClosedException"/> once the link is gone.</summary>
    public async Task<DeviceMessage?> NextAnswerAsync(ChannelReader<DeviceMessage> answers, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            return await answers.ReadAsync(linked.Token);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public void ForgetAnswers(uint id)
    {
        lock (_lock)
        {
            _answers.Remove(id);
        }
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
        }
        finally
        {
            _send.Release();
        }
    }

    /// <summary>Starts the closing handshake; the socket is dropped if the device doesn't answer within <see cref="CloseTimeout"/>.</summary>
    public async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        await _send.WaitAsync();
        try
        {
            if (_closeSent || socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            {
                return;
            }

            _closeSent = true;
            using var timeout = new CancellationTokenSource(CloseTimeout, time);
            await socket.CloseOutputAsync(status, reason, timeout.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException)
        {
            socket.Abort();
        }
        finally
        {
            _send.Release();
        }

        _ = DropUnansweredAsync();
    }

    /// <summary>
    /// The device's events for a driver: <see cref="XiaoConnected"/>, the last state if there is one, then each event
    /// until the socket closes, when the reader completes.
    /// </summary>
    public DeviceSubscription Subscribe()
    {
        var channel = Channel.CreateUnbounded<DriverEvent>(new UnboundedChannelOptions { SingleReader = true });
        lock (_lock)
        {
            channel.Writer.TryWrite(new XiaoConnected());
            if (_state is { } state)
            {
                channel.Writer.TryWrite(new KvmStateChanged(ToKvmState(state)));
            }

            if (_ended)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                _subscribers.Add(channel);
            }
        }

        return new DeviceSubscription(channel.Reader, () => Unsubscribe(channel));
    }

    /// <summary>Passes an event (a log line) to every subscriber.</summary>
    public void Publish(DriverEvent driverEvent)
    {
        lock (_lock)
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryWrite(driverEvent);
            }
        }
    }

    public static KvmState ToKvmState(StateReport state) =>
        state.Power switch
        {
            DeviceLink.KvmPower.On => new KvmState(Drivers.KvmPower.On, state.Input),
            DeviceLink.KvmPower.Starting => new KvmState(Drivers.KvmPower.Starting, null),
            _ => new KvmState(Drivers.KvmPower.Off, null),
        };

    private async Task<(uint Id, ChannelReader<DeviceMessage> Answers)> SendAsync(
        Func<uint, ServiceMessage> create,
        bool expectsAnswers,
        CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            var id = ++_lastId;
            var answers = Channel.CreateUnbounded<DeviceMessage>(new UnboundedChannelOptions { SingleReader = true });
            if (expectsAnswers)
            {
                lock (_lock)
                {
                    if (_ended)
                    {
                        answers.Writer.TryComplete();
                    }
                    else
                    {
                        _answers[id] = answers;
                    }
                }
            }

            // Through the union's type info: a variant written on its own would lose its "type".
            var bytes = JsonSerializer.SerializeToUtf8Bytes(create(id), DeviceLinkJsonContext.Default.ServiceMessage);
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            return (id, answers.Reader);
        }
        finally
        {
            _send.Release();
        }
    }

    // A whole message, or null once the device closed (answering its close). Too big a message closes with 1009.
    private async Task<Frame?> ReceiveFrameAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var message = new ArrayBufferWriter<byte>();
        try
        {
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    await CloseAsync(socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure, string.Empty);
                    return null;
                }

                if (message.WrittenCount + received.Count > MaxMessageBytes)
                {
                    logger.LogWarning("A device sent a message over {Limit} bytes.", MaxMessageBytes);
                    await CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big");
                    return null;
                }

                message.Write(buffer.AsSpan(0, received.Count));
                if (received.EndOfMessage)
                {
                    return new Frame(received.MessageType, message.WrittenMemory);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The message, or null for one to skip: an unknown type (ignored), or one that closed the socket.
    private async Task<DeviceMessage?> ReadAsync(Frame frame)
    {
        if (frame.Type == WebSocketMessageType.Binary)
        {
            await CloseAsync(WebSocketCloseStatus.InvalidMessageType, "binary frames carry firmware, to the device only");
            return null;
        }

        string? type;
        try
        {
            using var json = JsonDocument.Parse(frame.Bytes);
            type = json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("type", out var typeProperty)
                && typeProperty.ValueKind == JsonValueKind.String
                    ? typeProperty.GetString()
                    : null;
            if (type is not null && !DeviceTypes.Contains(type))
            {
                logger.LogInformation("A device sent a message of type '{Type}', which this service doesn't know; ignored.", type);
                return null;
            }

            if (type is not null)
            {
                return json.RootElement.Deserialize(DeviceLinkJsonContext.Default.DeviceMessage);
            }
        }
        catch (JsonException exception)
        {
            logger.LogWarning("A device sent a message that doesn't fit the contract: {Reason}", exception.Message);
            await CloseAsync(WebSocketCloseStatus.InvalidPayloadData, "not a message of the contract");
            return null;
        }

        logger.LogWarning("A device sent a message without a type.");
        await CloseAsync(WebSocketCloseStatus.InvalidPayloadData, "a message needs its type");
        return null;
    }

    private async Task DispatchAsync(DeviceMessage message)
    {
        if (message is StateReport state)
        {
            lock (_lock)
            {
                _state = state;
            }

            Publish(new KvmStateChanged(ToKvmState(state)));
        }

        var replyTo = message switch
        {
            Pressed pressed => pressed.ReplyTo,
            Ack ack => ack.ReplyTo,
            FirmwareProgress progress => progress.ReplyTo,
            SetupKey key => key.ReplyTo,
            _ => (uint?)null,
        };
        if (replyTo is { } answered)
        {
            Channel<DeviceMessage>? waiting;
            lock (_lock)
            {
                _answers.TryGetValue(answered, out waiting);
            }

            if (waiting is not null)
            {
                waiting.Writer.TryWrite(message);
                return;
            }
        }

        if (OnMessage is { } handler)
        {
            try
            {
                await handler(message);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Handling a device's message failed.");
            }
        }
    }

    private void Unsubscribe(Channel<DriverEvent> channel)
    {
        lock (_lock)
        {
            _subscribers.Remove(channel);
        }
    }

    private async Task DropUnansweredAsync()
    {
        try
        {
            await _closed.Task.WaitAsync(CloseTimeout, time);
        }
        catch (TimeoutException)
        {
            socket.Abort();
        }
    }

    private void End()
    {
        lock (_lock)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            foreach (var answers in _answers.Values)
            {
                answers.Writer.TryComplete(new ChannelClosedException("The device's link closed."));
            }

            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryComplete();
            }

            _answers.Clear();
            _subscribers.Clear();
        }

        _closed.TrySetResult();
    }

    private sealed record Frame(WebSocketMessageType Type, ReadOnlyMemory<byte> Bytes);
}
