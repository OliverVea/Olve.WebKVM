using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Olve.Results;
using Olve.Utilities.Ids;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// A driver with no hardware: each switch is on, its input a number in memory starting at 1, whatever its address.
/// Development (<c>appsettings.Development.json</c>) and the tests run it.
/// </summary>
public sealed class InMemoryKvmDriver : IKvmDriver
{
    // One lock for the inputs and the streams: a stream's first state and the changes after it never cross,
    // so a stream sees every change after its first state, in order.
    private readonly Lock _lock = new();
    private readonly Dictionary<Id<KvmSwitch>, int> _inputs = [];
    private readonly List<Subscriber> _subscribers = [];

    public Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _inputs[kvmSwitch.Id] = input;
            var changed = new KvmStateChanged(StateOf(kvmSwitch.Id));
            foreach (var subscriber in _subscribers)
            {
                if (subscriber.SwitchId == kvmSwitch.Id)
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
        var subscriber = Subscribe(kvmSwitch.Id);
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

    private Subscriber Subscribe(Id<KvmSwitch> switchId)
    {
        var subscriber = new Subscriber(switchId, Channel.CreateUnbounded<DriverEvent>(new UnboundedChannelOptions { SingleReader = true }));
        lock (_lock)
        {
            subscriber.Events.Writer.TryWrite(new KvmStateChanged(StateOf(switchId)));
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
    private KvmState StateOf(Id<KvmSwitch> switchId) => new(KvmPower.On, _inputs.GetValueOrDefault(switchId, 1));

    private sealed record Subscriber(Id<KvmSwitch> SwitchId, Channel<DriverEvent> Events);
}
