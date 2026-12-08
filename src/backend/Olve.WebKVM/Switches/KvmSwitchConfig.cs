namespace Olve.WebKVM.Switches;

/// <summary>One <c>Kvm:Switches:&lt;key&gt;</c> section: the XIAO's ESPHome address is set per deployment.</summary>
public sealed record KvmSwitchConfig(string Key, string Name, int InputCount, Uri? Address);
