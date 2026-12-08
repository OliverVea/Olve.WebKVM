using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// The <c>Kvm</c> configuration: the driver and, for the ESPHome driver, the XIAOs' web server credentials (null for
/// any other driver, and for an ESPHome driver without them). The switches themselves are runtime configuration (<see cref="SwitchCatalog"/>).
/// </summary>
public sealed record KvmSettings(KvmDriverKind Driver, EspHomeCredentials? EspHome = null)
{
    /// <summary>
    /// <c>Kvm:InMemory:Simulate</c>, for the in-memory driver only: each switch acts like a KC-KVM842 with sources on
    /// inputs 1 to 3 and a monitor on its output, logs as one does, and takes <see cref="InMemoryKvmDriver.PressDelay"/>
    /// per press. Off unless set.
    /// </summary>
    public bool Simulate { get; init; }
}
