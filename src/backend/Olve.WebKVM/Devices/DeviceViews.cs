using Olve.Utilities.Stores;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Devices;

/// <summary>What a switch's <c>connection</c> shows of its device (<see cref="DeviceView"/>); null for an ESPHome switch.</summary>
public sealed class DeviceViews(EntityStore<Device> devices, ShippedFirmware firmware)
{
    public DeviceView? Of(KvmSwitch kvmSwitch) =>
        kvmSwitch.Connection is not DeviceConnection connection ? null
        : devices.TryGet(connection.DeviceId, out var device) && device is not null
            ? new DeviceView(device.Firmware, device.IsRevoked ? null : firmware.Offers(device.Firmware), device.IsRevoked)
            : new DeviceView(string.Empty, null, NeedsSetup: true);
}
