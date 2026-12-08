using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// What the service last saw of a switch: whether it is connected to its XIAO, and the switch's state as the XIAO last
/// reported it (null while unknown). Memory only, and written only by <see cref="SwitchMonitor"/>.
/// </summary>
public sealed record SwitchObservation(Id<KvmSwitch> Id, bool Connected, KvmState? State) : IHasId<Id<KvmSwitch>>
{
    /// <summary>Not connected to the XIAO: the switch is unavailable.</summary>
    public static SwitchObservation Unavailable(Id<KvmSwitch> id) => new(id, false, null);
}
