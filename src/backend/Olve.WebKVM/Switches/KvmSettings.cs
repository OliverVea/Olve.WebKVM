using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// The <c>Kvm</c> configuration: the driver and, for the ESPHome driver, the XIAOs' web server credentials (null for
/// any other driver). The switches themselves are runtime configuration (<see cref="SwitchCatalog"/>).
/// </summary>
public sealed record KvmSettings(KvmDriverKind Driver, EspHomeCredentials? EspHome = null);
