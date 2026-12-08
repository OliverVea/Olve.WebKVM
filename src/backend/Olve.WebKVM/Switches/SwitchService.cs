using Olve.Utilities.Ids;
using Olve.Utilities.Stores;

namespace Olve.WebKVM.Switches;

/// <summary>
/// The switches with their observed state, which <see cref="SwitchMonitor"/> keeps. Reads only: it never presses and
/// never calls a XIAO.
/// </summary>
public sealed class SwitchService(EntityStore<KvmSwitch> switches, EntityStore<SwitchObservation, Id<KvmSwitch>> observations)
{
    /// <summary>Every switch with its state, by key.</summary>
    public IReadOnlyList<SwitchReading> List() =>
        [.. switches.List().OrderBy(s => s.Key, StringComparer.Ordinal).Select(Read)];

    /// <summary>The switch with what was last observed of it; unavailable before anything was.</summary>
    public SwitchReading Read(KvmSwitch kvmSwitch) =>
        observations.TryGet(kvmSwitch.Id, out var observation) && observation is not null
            ? new SwitchReading(kvmSwitch, observation.Connected, observation.State)
            : new SwitchReading(kvmSwitch, false, null);
}
