using Olve.Utilities.Ids;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Profiles;

/// <summary>The input one switch goes to.</summary>
public sealed record ProfileInput(Id<KvmSwitch> SwitchId, int Input);
