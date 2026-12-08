using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Olve.TypeSpec;

namespace Olve.WebKVM.Streaming;

/// <summary>
/// Fans live events out to every connected stream (from Olve.Pipelines, without its per-pipeline filter). Ids
/// are <c>&lt;epoch&gt;-&lt;seq&gt;</c>, the epoch being when this run of the service started, so a reconnecting
/// client's <c>Last-Event-ID</c> says whether it missed anything; nothing is replayed. A client
/// <see cref="ClientCapacity"/> events behind is disconnected.
/// </summary>
public sealed class ChangeBroadcaster(TimeProvider time, ILogger<ChangeBroadcaster> logger)
{
    public const int ClientCapacity = 256;

    private readonly Lock _lock = new();
    private readonly List<ChangeSubscription> _subscribers = [];
    private long _seq;

    /// <summary>This run of the service: the start time in Unix milliseconds.</summary>
    public string Epoch { get; } = time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    public int SubscriberCount
    {
        get
        {
            lock (_lock)
            {
                return _subscribers.Count;
            }
        }
    }

    public void Publish(Contract.KvmEvent payload)
    {
        lock (_lock)
        {
            _seq++;
            var item = new ServerSentEvent<Contract.KvmEvent>(payload, IdOf(_seq));
            foreach (var subscriber in _subscribers)
            {
                if (!subscriber.Writer.TryWrite(item) && subscriber.Writer.TryComplete())
                {
                    logger.LogInformation("Disconnecting a slow event stream client ({Capacity} events behind)", ClientCapacity);
                }
            }
        }
    }

    /// <summary>
    /// A subscription to every event from now on. It needs a resync when <paramref name="lastEventId"/> is
    /// given but is not this epoch's latest id (another epoch, an older event, one this run never issued, or not
    /// an id at all): only the latest id vouches that nothing was missed.
    /// </summary>
    public ChangeSubscription Subscribe(string? lastEventId)
    {
        var channel = Channel.CreateBounded<ServerSentEvent<Contract.KvmEvent>>(new BoundedChannelOptions(ClientCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });

        lock (_lock)
        {
            var needsResync = lastEventId is not null && !(TryParse(lastEventId, out var seen) && seen == _seq);
            var subscription = new ChangeSubscription(this, channel, IdOf(_seq), needsResync);
            _subscribers.Add(subscription);
            return subscription;
        }
    }

    /// <summary><c>hello</c>, then <c>resync</c> if the client missed events, then every event, with a heartbeat while idle.</summary>
    public async IAsyncEnumerable<ServerSentEvent<Contract.KvmEvent>> StreamAsync(
        string? lastEventId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var subscription = Subscribe(lastEventId);
        yield return new ServerSentEvent<Contract.KvmEvent>(new Contract.StreamHello { Epoch = Epoch }, subscription.CurrentId);
        if (subscription.NeedsResync)
        {
            yield return new ServerSentEvent<Contract.KvmEvent>(new Contract.StreamResync { Reason = "missed-events" });
        }

        await foreach (var item in SseStreams.WithHeartbeat(subscription.Reader, time, SseStreams.HeartbeatInterval, Heartbeat, cancellationToken))
        {
            yield return item;
        }
    }

    public static ServerSentEvent<Contract.KvmEvent> Heartbeat() => new(new Contract.Heartbeat());

    internal void Remove(ChangeSubscription subscription)
    {
        lock (_lock)
        {
            _subscribers.Remove(subscription);
        }
    }

    private string IdOf(long seq) => $"{Epoch}-{seq.ToString(CultureInfo.InvariantCulture)}";

    private bool TryParse(string eventId, out long seq)
    {
        seq = 0;
        var dash = eventId.LastIndexOf('-');
        return dash > 0
               && eventId.AsSpan(0, dash).SequenceEqual(Epoch)
               && long.TryParse(eventId.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }
}

/// <summary>One connected stream's queue of events; disposing it unsubscribes.</summary>
public sealed class ChangeSubscription : IDisposable
{
    private readonly ChangeBroadcaster _owner;
    private readonly Channel<ServerSentEvent<Contract.KvmEvent>> _channel;

    internal ChangeSubscription(ChangeBroadcaster owner, Channel<ServerSentEvent<Contract.KvmEvent>> channel, string currentId, bool needsResync)
    {
        _owner = owner;
        _channel = channel;
        CurrentId = currentId;
        NeedsResync = needsResync;
    }

    /// <summary>The id of the latest event when it subscribed: <c>hello</c>'s id.</summary>
    public string CurrentId { get; }

    public bool NeedsResync { get; }

    public ChannelReader<ServerSentEvent<Contract.KvmEvent>> Reader => _channel.Reader;

    internal ChannelWriter<ServerSentEvent<Contract.KvmEvent>> Writer => _channel.Writer;

    public void Dispose()
    {
        _owner.Remove(this);
        _channel.Writer.TryComplete();
    }
}
