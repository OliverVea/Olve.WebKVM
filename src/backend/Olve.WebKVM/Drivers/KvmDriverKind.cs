namespace Olve.WebKVM.Drivers;

/// <summary>
/// Which <see cref="IKvmDriver"/> the service runs for ESPHome switches (<c>Kvm:Driver</c>). Device switches always go
/// through <see cref="DeviceKvmDriver"/>: their devices connect to the service.
/// </summary>
public enum KvmDriverKind
{
    /// <summary><see cref="InMemoryKvmDriver"/>: no hardware. Development (<c>appsettings.Development.json</c>) and the tests.</summary>
    InMemory,

    /// <summary>
    /// <see cref="EspHomeKvmDriver"/>: the XIAOs' ESPHome web servers. The default, so a deployment runs it. Without
    /// <c>Kvm:EspHome</c> credentials, <see cref="UnconfiguredEspHomeDriver"/>: its switches stay unavailable.
    /// </summary>
    EspHome,
}
