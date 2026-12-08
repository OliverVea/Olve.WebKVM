using Microsoft.Extensions.Logging.Abstractions;
using Olve.Utilities.Stores;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests;

/// <summary>The device parts as the tests need them: no firmware shipped.</summary>
internal static class TestDevices
{
    public static DeviceSettings Settings { get; } =
        new(null, TimeSpan.FromMinutes(30), Path.Combine(Path.GetTempPath(), "webkvm-tests-no-firmware"));

    public static DeviceViews Views(EntityStore<Device> devices) =>
        new(devices, new ShippedFirmware(Settings, NullLogger<ShippedFirmware>.Instance));

    public static DeviceHub Hub(EntityStore<Device> devices, EntityStore<KvmSwitch> switches, TimeProvider time) =>
        new(devices, switches, time, NullLogger<DeviceHub>.Instance);
}
