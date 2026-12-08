using Olve.Utilities.Ids;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Requests;

/// <summary>An input of one switch: where a machine sits, or what a profile sets.</summary>
public sealed record SwitchTarget(Id<KvmSwitch> SwitchId, int Input);
