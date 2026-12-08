using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// What the service last saw of a switch: whether it is connected to its XIAO, the switch's state as the XIAO last
/// reported it (null while unknown), and its inputs and output as its serial log last told them. Memory only, and
/// written only by <see cref="SwitchMonitor"/>.
/// </summary>
public sealed record SwitchObservation(Id<KvmSwitch> Id, bool Connected, KvmState? State) : IHasId<Id<KvmSwitch>>
{
    public SwitchSignals Signals { get; init; } = SwitchSignals.Unknown;

    /// <summary>Not connected to the XIAO: the switch is unavailable.</summary>
    public static SwitchObservation Unavailable(Id<KvmSwitch> id) => new(id, false, null);
}
