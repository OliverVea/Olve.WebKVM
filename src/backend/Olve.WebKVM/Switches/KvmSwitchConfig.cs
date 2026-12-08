namespace Olve.WebKVM.Switches;

/// <summary>
/// One <c>Kvm:Switches:&lt;key&gt;</c> section. <see cref="Address"/> is its XIAO's ESPHome web server, e.g.
/// <c>http://kvm-poc.local</c>; the EspHome driver needs it for every switch.
/// </summary>
public sealed record KvmSwitchConfig(string Key, string Name, int InputCount, Uri? Address);
