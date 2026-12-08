using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>A switch, whether the service is connected to its XIAO, and its observed state; null while unknown.</summary>
public sealed record SwitchReading(KvmSwitch Switch, bool Connected, KvmState? State);
