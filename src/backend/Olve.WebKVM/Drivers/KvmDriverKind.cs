namespace Olve.WebKVM.Drivers;

/// <summary>Which <see cref="IKvmDriver"/> the service runs (<c>Kvm:Driver</c>).</summary>
public enum KvmDriverKind
{
    /// <summary><see cref="InMemoryKvmDriver"/>: no hardware.</summary>
    InMemory,

    /// <summary><see cref="EspHomeKvmDriver"/>: the XIAOs' ESPHome web servers.</summary>
    EspHome,
}
