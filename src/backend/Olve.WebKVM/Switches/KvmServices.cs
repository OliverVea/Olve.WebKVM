using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Stores;

namespace Olve.WebKVM.Switches;

public static class KvmServices
{
    private const string SnapshotKey = "switches.json";

    /// <summary>The switches from <c>Kvm:Switches</c>, the driver <c>Kvm:Driver</c> names, the switch store and the request queue.</summary>
    public static void AddKvmServices(this IServiceCollection services, IConfiguration configuration, StorageMode storage)
    {
        var settings = KvmConfiguration.Read(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(new EntityStore<KvmSwitch>([]));
        services.AddSingleton<IAsyncOnStartup, KvmSwitchSeeder>();
        services.AddSingleton<SwitchService>();
        services.TryAddSingleton(TimeProvider.System);

        // Switch requests are memory only: a press never survives a restart.
        services.AddSingleton(new EntityStore<SwitchRequest>([]));
        services.AddSingleton<SwitchRequestQueue>();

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
