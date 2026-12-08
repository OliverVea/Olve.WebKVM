using System.Collections.Concurrent;
using Olve.Utilities.Ids;

namespace Olve.WebKVM.Switches;

/// <summary>
/// When each switch whose event stream ended is due to reconnect (<see cref="SwitchMonitor"/> keeps it), so a 503
/// <c>xiao-unreachable</c> can say when to retry. Kept out of <see cref="SwitchObservation"/>: a retry cycle would
/// otherwise change the observation, and publish a <c>switch.state</c>, every few seconds.
/// </summary>
public sealed class SwitchReconnects
{
    private readonly ConcurrentDictionary<Id<KvmSwitch>, DateTimeOffset> _due = new();

    /// <summary>When the switch's next connect attempt is due; null while it streams or an attempt is under way.</summary>
    public DateTimeOffset? DueAt(Id<KvmSwitch> switchId) => _due.TryGetValue(switchId, out var at) ? at : null;

    internal void Schedule(Id<KvmSwitch> switchId, DateTimeOffset at) => _due[switchId] = at;

    internal void Clear(Id<KvmSwitch> switchId) => _due.TryRemove(switchId, out _);
}
