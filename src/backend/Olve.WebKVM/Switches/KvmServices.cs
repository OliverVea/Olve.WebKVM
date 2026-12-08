using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Stores;

namespace Olve.WebKVM.Switches;

public static class KvmServices
{
    private const string SnapshotKey = "switches.json";

    /// <summary>
    /// The driver <c>Kvm:Driver</c> names, the switch store (persisted) and the catalog that writes it, the monitor
    /// that keeps the switches' observed state and the request queue.
    /// </summary>
    public static void AddKvmServices(this IServiceCollection services, IConfiguration configuration, StorageMode storage)
    {
        var settings = KvmConfiguration.Read(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(new EntityStore<KvmSwitch>([]));
        services.AddSingleton<SwitchCatalog>();
        services.AddSingleton<SwitchCreateReplays>();
        services.AddSingleton<SwitchService>();

        // Observed state is memory only: every switch is unavailable after a restart until its XIAO connects.
        services.AddSingleton(new EntityStore<SwitchObservation, Id<KvmSwitch>>([]));
        services.AddSingleton<SwitchObservations>();
        services.AddSingleton<SwitchReconnects>();
        services.AddSingleton<IAsyncOnStartup, SwitchMonitor>();
        services.TryAddSingleton(TimeProvider.System);

        // Switch requests are memory only: a press never survives a restart.
        services.AddSingleton(new EntityStore<SwitchRequest>([]));
        services.AddSingleton<SwitchRequestQueue>();

        if (settings.EspHome is { } credentials)
        {
            services.AddSingleton<IKvmDriver>(provider => new EspHomeKvmDriver(
                credentials,
                EspHomeKvmDriver.CreateHandler(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<EspHomeKvmDriver>>()));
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
