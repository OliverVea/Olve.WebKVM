namespace Olve.WebKVM.Switches;

/// <summary>A switch and its active input as just read; null when its XIAO did not answer.</summary>
public sealed record SwitchReading(KvmSwitch Switch, int? ActiveInput);
