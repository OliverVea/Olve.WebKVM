using System.Text.Json;
using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Stores;

namespace Olve.WebKVM.Switches;

public static class KvmServices
{
    private const string SnapshotKey = "switches.json";

    /// <summary>The switches from <c>Kvm:Switches</c>, the driver <c>Kvm:Driver</c> names, and the switch store.</summary>
    public static void AddKvmServices(this IServiceCollection services, IConfiguration configuration, StorageMode storage)
    {
        var settings = KvmConfiguration.Read(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(new EntityStore<KvmSwitch>([]));
        services.AddSingleton<IAsyncOnStartup, KvmSwitchSeeder>();
        services.AddSingleton<SwitchService>();

        if (settings.Driver == KvmDriverKind.EspHome)
        {
            services.AddSingleton<IKvmDriver, EspHomeKvmDriver>();
        }
        else
        {
            services.AddSingleton<IKvmDriver, InMemoryKvmDriver>();
        }

        services.AddEntityStorePersistence<KvmSwitch>(
            key: SnapshotKey,
            serialize: switches => JsonSerializer.SerializeToUtf8Bytes(switches, AppJsonContext.Default.IReadOnlyListKvmSwitch),
            deserialize: bytes => JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListKvmSwitch),
            mode: storage);
    }
}
