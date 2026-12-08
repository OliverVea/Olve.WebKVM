using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// The <c>Kvm</c> configuration: the driver, the switches it drives and, for the ESPHome driver, the XIAOs' web server
/// credentials (null for any other driver).
/// </summary>
public sealed record KvmSettings(KvmDriverKind Driver, IReadOnlyList<KvmSwitchConfig> Switches, EspHomeCredentials? EspHome = null)
{
    public KvmSwitchConfig? Find(string key) =>
        Switches.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
}
