using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>A switch and its state as just read; null when its XIAO did not answer.</summary>
public sealed record SwitchReading(KvmSwitch Switch, KvmState? State);
