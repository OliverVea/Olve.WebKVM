using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Olve.Results;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// A driver with no hardware: each switch is on, its input a number in memory starting at 1. The default
/// (<c>Kvm:Driver</c>) until <see cref="EspHomeKvmDriver"/> talks to the XIAOs, and what tests switch.
/// </summary>
public sealed class InMemoryKvmDriver : IKvmDriver
{
    // One lock for the inputs and the streams: a stream's first state and the changes after it never cross,
    // so a stream sees every change after its first state, in order.
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Subscriber> _subscribers = [];

    public Task<Result<KvmState>> ReadStateAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return Task.FromResult<Result<KvmState>>(StateOf(kvmSwitch.Key));
        }
    }

    public Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _inputs[kvmSwitch.Key] = input;
            var changed = new KvmStateChanged(StateOf(kvmSwitch.Key));
            foreach (var subscriber in _subscribers)
            {
                if (string.Equals(subscriber.Key, kvmSwitch.Key, StringComparison.OrdinalIgnoreCase))
                {
                    subscriber.Events.Writer.TryWrite(changed);
                }
            }
        }

        return Task.FromResult(Result.Success());
    }

    public async IAsyncEnumerable<DriverEvent> StreamEventsAsync(
        KvmSwitch kvmSwitch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var subscriber = Subscribe(kvmSwitch.Key);
        try
        {
            await foreach (var driverEvent in subscriber.Events.Reader.ReadAllAsync(cancellationToken))
            {
                yield return driverEvent;
            }
        }
        finally
        {
            Unsubscribe(subscriber);
        }
    }

    private Subscriber Subscribe(string key)
    {
        var subscriber = new Subscriber(key, Channel.CreateUnbounded<DriverEvent>(new UnboundedChannelOptions { SingleReader = true }));
        lock (_lock)
        {
            subscriber.Events.Writer.TryWrite(new KvmStateChanged(StateOf(key)));
            _subscribers.Add(subscriber);
        }

        return subscriber;
    }

    private void Unsubscribe(Subscriber subscriber)
    {
        lock (_lock)
        {
            _subscribers.Remove(subscriber);
        }
    }

    // Under _lock.
    private KvmState StateOf(string key) => new(KvmPower.On, _inputs.GetValueOrDefault(key, 1));

    private sealed record Subscriber(string Key, Channel<DriverEvent> Events);
}
