using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// A switch's state as its XIAO last reported it; null while unknown (no report since the service started, or
/// its event stream ended). Memory only, and written only by <see cref="SwitchMonitor"/>.
/// </summary>
public sealed record SwitchObservation(Id<KvmSwitch> Id, KvmState? State) : IHasId<Id<KvmSwitch>>;
