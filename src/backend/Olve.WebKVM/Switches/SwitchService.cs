using Olve.Utilities.Ids;
using Olve.Utilities.Stores;

namespace Olve.WebKVM.Switches;

/// <summary>
/// The configured switches with their observed state, which <see cref="SwitchMonitor"/> keeps. Reads only: it
/// never presses and never calls a XIAO.
/// </summary>
public sealed class SwitchService(EntityStore<KvmSwitch> switches, EntityStore<SwitchObservation, Id<KvmSwitch>> observations)
{
    /// <summary>Every switch with its state, by key.</summary>
    public IReadOnlyList<SwitchReading> List() =>
        [.. switches.List().OrderBy(s => s.Key, StringComparer.Ordinal).Select(Read)];

    /// <summary>The switch with its observed state; null while unknown.</summary>
    public SwitchReading Read(KvmSwitch kvmSwitch) =>
        new(kvmSwitch, observations.TryGet(kvmSwitch.Id, out var observation) ? observation?.State : null);
}
