using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>A switch and its observed state; null while unknown.</summary>
public sealed record SwitchReading(KvmSwitch Switch, KvmState? State);
