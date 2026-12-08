using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Writes the observed state (<see cref="SwitchMonitor"/>, one writer per switch) and lets the request queue
/// read and wait on it. A write shows here only once the store's write has returned, so its store events, and
/// with them the <c>switch.state</c> broadcast, have gone out before anyone acts on it.
/// </summary>
public sealed class SwitchObservations(EntityStore<SwitchObservation, Id<KvmSwitch>> store)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Id<KvmSwitch>, Published> _published = [];

    /// <summary>Writes the observation to the store, then shows it to <see cref="Latest"/> and the waiters.</summary>
    public void Set(SwitchObservation observation)
    {
        store.Set(observation);
        Published? previous;
        lock (_lock)
        {
            _published.Remove(observation.Id, out previous);
            _published[observation.Id] = new Published(observation.State);
        }

        previous?.Changed.TrySetResult();
    }

    /// <summary>Drops a removed switch's observation. Its waiters are cancelled by then (the request queue).</summary>
    public void Forget(Id<KvmSwitch> switchId)
    {
        _ = store.Delete(switchId);
        lock (_lock)
        {
            _published.Remove(switchId);
        }
    }

    /// <summary>The switch's state as last written, its events already out; null while unknown.</summary>
    public KvmState? Latest(Id<KvmSwitch> switchId)
    {
        lock (_lock)
        {
            return _published.GetValueOrDefault(switchId)?.State;
        }
    }

    /// <summary>Completes once the switch's state as written, the latest first, satisfies <paramref name="reached"/>.</summary>
    public async Task WaitUntilAsync(Id<KvmSwitch> switchId, Func<KvmState?, bool> reached, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (!_published.TryGetValue(switchId, out var published))
                {
                    published = new Published(null);
                    _published[switchId] = published;
                }

                if (reached(published.State))
                {
                    return;
                }

                changed = published.Changed.Task;
            }

            await changed.WaitAsync(cancellationToken);
        }
    }

    private sealed class Published(KvmState? state)
    {
        public KvmState? State { get; } = state;

        public TaskCompletionSource Changed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
