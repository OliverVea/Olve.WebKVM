using System.Text.Json;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Stores;

namespace Olve.WebKVM.Devices;

public static class DeviceServices
{
    private const string SnapshotKey = "devices.json";

    /// <summary>
    /// The device link: the devices (persisted, tombstones included), the setups (memory only), the hub of the devices'
    /// sockets, the firmware this service ships and the link's authentication.
    /// </summary>
    public static void AddDeviceServices(this IServiceCollection services, IConfiguration configuration, StorageMode storage)
    {
        services.AddSingleton(DeviceSettings.Read(configuration));
        services.AddSingleton(new EntityStore<Device>([]));
        services.AddSingleton(new EntityStore<DeviceSetup>([]));
        services.AddSingleton<ShippedFirmware>();
        services.AddSingleton<DeviceViews>();
        services.AddSingleton<DeviceHub>();
        services.AddSingleton<DeviceSetups>();
        services.AddSingleton<SetupAttempts>();
        services.AddSingleton<DeviceLinkAccess>();
        services.AddSingleton<DeviceKvmDriver>();
        services.AddHttpContextAccessor();
        services.AddEntityStorePersistence<Device>(
            key: SnapshotKey,
            serialize: stored => JsonSerializer.SerializeToUtf8Bytes(stored, AppJsonContext.Default.IReadOnlyListDevice),
            deserialize: bytes => JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListDevice),
            mode: storage);
    }
}
