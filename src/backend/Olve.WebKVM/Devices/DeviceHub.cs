using System.Buffers.Binary;
using System.Net.WebSockets;
using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.DeviceLink;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Olve.WebKVM.Devices;

/// <summary>
/// The devices' sockets, one per device: a newer socket of the same device replaces the older one (4004). Presses,
/// resets and firmware go out through it, and its log and serial lines go to the service's logs, scoped by switch key,
/// device id and boot id. A revoked device that connects is welcomed, told to reset to setup, and never counts as
/// connected. Memory only, so the service runs as one replica.
/// </summary>
public sealed class DeviceHub(
    EntityStore<Device> devices,
    EntityStore<KvmSwitch> switches,
    TimeProvider time,
    ILogger<DeviceHub> logger)
{
    /// <summary>How long a <c>press</c> waits for <c>pressed</c>: the device holds the line low for 150 ms.</summary>
    public static readonly TimeSpan PressTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long other messages wait for their <c>ack</c>.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a firmware transfer waits for the device's next <c>firmware-progress</c>.</summary>
    public static readonly TimeSpan ProgressTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The most firmware bytes sent and not yet acknowledged.</summary>
    public const int FirmwareWindow = 64 * 1024;

    /// <summary>The image bytes per binary frame, after its 4-byte offset.</summary>
    public const int FirmwareChunk = 4 * 1024;

    private readonly Lock _lock = new();
    private readonly Dictionary<Id<Device>, DeviceSession> _sessions = [];
    private readonly Dictionary<Id<Device>, TaskCompletionSource<DeviceSession>> _waiting = [];
    private readonly HashSet<Id<Device>> _updating = [];

    /// <summary>
    /// A device connected with its credential and said hello: welcome it, record its firmware and make the socket its
    /// connection. A revoked device is told to reset instead, once its socket runs.
    /// </summary>
    public async Task AttachAsync(Device device, DeviceSession session, CancellationToken cancellationToken)
    {
        var hello = session.Hello!;
        await session.SendAsync(id => new Welcome { Id = id, ReplyTo = hello.Id, Protocol = DeviceSession.Protocol, Setup = false }, cancellationToken);
        if (device.IsRevoked)
        {
            logger.LogInformation("Revoked device {DeviceId} connected; telling it to reset to setup.", device.Id.Value.Value);
            _ = TellToResetAsync(device.Id, session);
            return;
        }

        if (device.Firmware != hello.Firmware)
        {
            devices.Set(device with { Firmware = hello.Firmware });
        }

        Adopt(device.Id, session);
    }

    /// <summary>Makes <paramref name="session"/> the device's connection (after <c>welcome</c>), closing an older one.</summary>
    public void Adopt(Id<Device> deviceId, DeviceSession session)
    {
        session.OnMessage = message => OnMessage(deviceId, session, message);
        DeviceSession? replaced;
        TaskCompletionSource<DeviceSession>? waiting;
        lock (_lock)
        {
            _sessions.Remove(deviceId, out replaced);
            _sessions[deviceId] = session;
            _waiting.Remove(deviceId, out waiting);
        }

        var hello = session.Hello!;
        logger.LogInformation(
            "Device {DeviceId} connected: firmware {Firmware}, boot {BootId}, reset reason {ResetReason}{SafeMode}.",
            deviceId.Value.Value,
            hello.Firmware,
            hello.BootId,
            hello.ResetReason,
            hello.SafeMode ? ", in safe mode" : string.Empty);
        if (replaced is not null)
        {
            _ = replaced.CloseAsync((WebSocketCloseStatus)(int)CloseCode.Replaced, "replaced by a newer socket");
        }

        waiting?.TrySetResult(session);
        _ = session.Closed.ContinueWith(_ => Detach(deviceId, session), TaskScheduler.Default);
    }

    /// <summary>The device's socket as soon as it has one.</summary>
    public Task<DeviceSession> WaitForSessionAsync(Id<Device> deviceId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(deviceId, out var session))
            {
                if (!session.Closed.IsCompleted)
                {
                    return Task.FromResult(session);
                }

                // Closed, its Detach still to come.
                _sessions.Remove(deviceId);
            }

            if (!_waiting.TryGetValue(deviceId, out var waiting))
            {
                waiting = new TaskCompletionSource<DeviceSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting[deviceId] = waiting;
            }

            return waiting.Task.WaitAsync(cancellationToken);
        }
    }

    public bool IsConnected(Id<Device> deviceId)
    {
        lock (_lock)
        {
            return _sessions.ContainsKey(deviceId);
        }
    }

    /// <summary>Presses the input's button: <c>press</c>, answered by <c>pressed</c> within <see cref="PressTimeout"/>.</summary>
    public async Task<Result> PressAsync(Id<Device> deviceId, int input, CancellationToken cancellationToken)
    {
        if (SessionOf(deviceId) is not { } session)
        {
            return new ResultProblem("its device is not connected.");
        }

        var answer = await session.RequestAsync(id => new Press { Id = id, Input = input }, PressTimeout, cancellationToken);
        if (answer.TryPickProblems(out var problems, out var message))
        {
            return problems;
        }

        return message switch
        {
            Pressed pressed when pressed.Input == input => Result.Success(),
            Ack { Ok: false } refused => new ResultProblem("it refused the press: {0}", refused.Reason ?? "no reason given."),
            _ => new ResultProblem("it answered the press with something else than 'pressed'."),
        };
    }

    /// <summary>
    /// Revokes the device's credential (it stays as a tombstone) and tells it to reset to setup: now if it is connected,
    /// else when it next connects. A device revoked already is told again.
    /// </summary>
    public void Revoke(Id<Device> deviceId)
    {
        if (devices.TryGet(deviceId, out var device) && device is not null && !device.IsRevoked)
        {
            devices.Set(device with { RevokedAt = time.GetUtcNow() });
            logger.LogInformation("Device {DeviceId} revoked.", deviceId.Value.Value);
        }

        DeviceSession? session;
        lock (_lock)
        {
            _sessions.Remove(deviceId, out session);
        }

        if (session is not null)
        {
            _ = TellToResetAsync(deviceId, session);
        }
    }

    /// <summary>
    /// Offers the device <paramref name="image"/> and sends it once accepted, in the background; its progress goes to the
    /// logs. A problem tagged <c>xiao-unreachable</c> while the device isn't connected, or one while an update is under way.
    /// </summary>
    public Result Update(Id<Device> deviceId, FirmwareImage image)
    {
        DeviceSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(deviceId, out session))
            {
                return new ResultProblem("Its device is not connected.") { Tags = ["xiao-unreachable"], IsRetryable = true };
            }

            if (!_updating.Add(deviceId))
            {
                return new ResultProblem("Its device is being updated already.");
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await TransferAsync(deviceId, session, image);
            }
            finally
            {
                lock (_lock)
                {
                    _updating.Remove(deviceId);
                }
            }
        });
        return Result.Success();
    }

    private DeviceSession? SessionOf(Id<Device> deviceId)
    {
        lock (_lock)
        {
            return _sessions.GetValueOrDefault(deviceId);
        }
    }

    private void Detach(Id<Device> deviceId, DeviceSession session)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(deviceId, out var current) && current == session)
            {
                _sessions.Remove(deviceId);
            }
        }

        logger.LogInformation("Device {DeviceId} disconnected.", deviceId.Value.Value);
    }

    private async Task TellToResetAsync(Id<Device> deviceId, DeviceSession session)
    {
        try
        {
            var answer = await session.RequestAsync(id => new ResetToSetup { Id = id }, AnswerTimeout, CancellationToken.None);
            if (answer.TryPickProblems(out var problems, out var message))
            {
                logger.LogWarning("Device {DeviceId} didn't confirm its reset to setup: {Problem}", deviceId.Value.Value, problems.First().FormattedMessage);
            }
            else if (message is Ack { Ok: false } refused)
            {
                logger.LogWarning("Device {DeviceId} refused to reset to setup: {Reason}", deviceId.Value.Value, refused.Reason);
            }
            else
            {
                logger.LogInformation("Device {DeviceId} resets to setup.", deviceId.Value.Value);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogInformation("Device {DeviceId}'s link closed before its reset to setup.", deviceId.Value.Value);
        }

        await session.CloseAsync(WebSocketCloseStatus.NormalClosure, "reset to setup");
    }

    private async Task TransferAsync(Id<Device> deviceId, DeviceSession session, FirmwareImage image)
    {
        uint offerId = 0;
        try
        {
            (offerId, var answers) = await session.SendExpectingAnswersAsync(id => new FirmwareOffer
            {
                Id = id,
                Version = image.Version,
                SizeBytes = (uint)image.Bytes.Length,
                Sha256 = image.Sha256,
            }, CancellationToken.None);
            var accepted = await session.NextAnswerAsync(answers, AnswerTimeout, CancellationToken.None);
            if (accepted is not Ack { Ok: true })
            {
                logger.LogWarning(
                    "Device {DeviceId} didn't take firmware {Version}: {Reason}",
                    deviceId.Value.Value,
                    image.Version,
                    accepted is Ack refused ? refused.Reason ?? "refused" : "no answer");
                return;
            }

            logger.LogInformation("Sending firmware {Version} to device {DeviceId}.", image.Version, deviceId.Value.Value);
            long acknowledged = 0;
            var offset = 0;
            while (offset < image.Bytes.Length)
            {
                while (answers.TryRead(out var early))
                {
                    if (!Progress(deviceId, early, ref acknowledged))
                    {
                        return;
                    }
                }

                if (offset - acknowledged >= FirmwareWindow)
                {
                    if (!Progress(deviceId, await session.NextAnswerAsync(answers, ProgressTimeout, CancellationToken.None), ref acknowledged))
                    {
                        return;
                    }

                    continue;
                }

                var length = Math.Min(FirmwareChunk, image.Bytes.Length - offset);
                var frame = new byte[4 + length];
                BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)offset);
                image.Bytes.AsSpan(offset, length).CopyTo(frame.AsSpan(4));
                await session.SendBinaryAsync(frame, CancellationToken.None);
                offset += length;
            }

            // Verifying, then rebooting (the link closes) or failed.
            while (Progress(deviceId, await session.NextAnswerAsync(answers, ProgressTimeout, CancellationToken.None), ref acknowledged))
            {
            }
        }
        catch (Exception exception) when (exception is System.Threading.Channels.ChannelClosedException or WebSocketException or ObjectDisposedException)
        {
            logger.LogInformation("Device {DeviceId}'s link closed during the firmware update.", deviceId.Value.Value);
        }
        finally
        {
            session.ForgetAnswers(offerId);
        }
    }

    // False once the transfer is over: failed, rebooting, or no progress in time.
    private bool Progress(Id<Device> deviceId, DeviceMessage? message, ref long acknowledged)
    {
        switch (message)
        {
            case FirmwareProgress { Phase: FirmwarePhase.Failed } failed:
                logger.LogWarning("Device {DeviceId}'s firmware update failed: {Reason}", deviceId.Value.Value, failed.Reason);
                return false;
            case FirmwareProgress { Phase: FirmwarePhase.Rebooting }:
                logger.LogInformation("Device {DeviceId} took its new firmware and reboots into it on trial.", deviceId.Value.Value);
                return false;
            case FirmwareProgress progress:
                acknowledged = progress.ReceivedBytes;
                return true;
            case null:
                logger.LogWarning("Device {DeviceId} reported no firmware progress within {Seconds} s; the update stops.", deviceId.Value.Value, ProgressTimeout.TotalSeconds);
                return false;
            default:
                return true;
        }
    }

    private Task OnMessage(Id<Device> deviceId, DeviceSession session, DeviceMessage message)
    {
        var key = devices.TryGet(deviceId, out var device) && device is not null && switches.TryGet(device.SwitchId, out var kvmSwitch) && kvmSwitch is not null
            ? kvmSwitch.Key
            : null;
        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["SwitchKey"] = key,
            ["DeviceId"] = deviceId.Value.Value,
            ["BootId"] = session.Hello?.BootId,
        });
        switch (message)
        {
            case SerialLines serial:
                foreach (var line in serial.Lines)
                {
                    logger.LogInformation("Serial {Seq}{Replay}: {Text}", line.Seq, serial.Replay ? " (replay)" : string.Empty, line.Text);
                    session.Publish(new KvmLogLine(KvmLogSource.Serial, line.Text) { Boot = serial.BootId, Sequence = line.Seq, Replay = serial.Replay });
                }

                break;
            case DeviceLog log:
                foreach (var line in log.Lines)
                {
                    logger.Log(LevelOf(line.Level), "Device {Tag} at {Uptime} s: {Text}", line.Tag, line.UptimeSeconds, line.Text);
                    session.Publish(new KvmLogLine(KvmLogSource.Xiao, line.Text));
                }

                break;
            case DeviceLink.Health health:
                logger.LogDebug(
                    "Health: RSSI {Rssi} dBm, {FreeHeap} bytes free, {Temperature} °C, up {Uptime} s.",
                    health.Rssi,
                    health.FreeHeapBytes,
                    health.ChipTemperatureCelsius,
                    health.UptimeSeconds);
                break;
            case StateReport:
                break;
            default:
                logger.LogDebug("Device sent an unexpected {Message}; ignored.", message.GetType().Name);
                break;
        }

        return Task.CompletedTask;
    }

    private static LogLevel LevelOf(DeviceLink.LogLevel level) =>
        level switch
        {
            DeviceLink.LogLevel.Error => LogLevel.Error,
            DeviceLink.LogLevel.Warn => LogLevel.Warning,
            DeviceLink.LogLevel.Info => LogLevel.Information,
            _ => LogLevel.Debug,
        };
}
