using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>The <c>Kvm</c> configuration: the driver and the switches it drives.</summary>
public sealed record KvmSettings(KvmDriverKind Driver, IReadOnlyList<KvmSwitchConfig> Switches)
{
    public KvmSwitchConfig? Find(string key) =>
        Switches.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
}
