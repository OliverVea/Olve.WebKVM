using Microsoft.Extensions.Logging.Abstractions;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests;

/// <summary>Switches and monitors as the tests need them.</summary>
internal static class TestSwitches
{
    /// <summary>A switch whose address never resolves (<c>.invalid</c>).</summary>
    public static KvmSwitch Kvm(string key = "kvm-1", int inputCount = 4, bool readsState = true) =>
        new(Id.New<KvmSwitch>(), key, "HDMI KVM 1", inputCount, new EspHomeConnection(new Uri($"http://{key}.invalid")), readsState);

    /// <summary>The switch's ESPHome address.</summary>
    public static Uri AddressOf(KvmSwitch kvmSwitch) => ((EspHomeConnection)kvmSwitch.Connection).Address;

    public static SwitchMonitor Monitor(
        EntityStore<KvmSwitch> switches,
        SwitchObservations observations,
        IKvmDriver driver,
        SwitchReconnects reconnects,
        TimeProvider time) =>
        new(switches, observations, driver, reconnects, new KvmSettings(KvmDriverKind.InMemory), time, NullLogger<SwitchMonitor>.Instance);
}
