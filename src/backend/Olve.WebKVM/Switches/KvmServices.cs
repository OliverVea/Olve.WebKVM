using Microsoft.Extensions.DependencyInjection.Extensions;
using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Stores;

namespace Olve.WebKVM.Switches;

public static class KvmServices
{
    private const string SnapshotKey = "switches.json";

    private const string EspHomeDriver = "esphome";

    /// <summary>
    /// The drivers (ESPHome switches through the one <c>Kvm:Driver</c> names, device switches through
    /// <see cref="DeviceKvmDriver"/>), the switch store (persisted) and the catalog that writes it, the monitor that keeps
    /// the switches' observed state and the request queue. Needs <see cref="DeviceServices.AddDeviceServices"/>.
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

        // A switch's log is memory only too: the last lines of this run.
        services.AddSingleton<SwitchLogs>();
        services.TryAddSingleton(TimeProvider.System);

        // Switch requests are memory only: a press never survives a restart.
        services.AddSingleton(new EntityStore<SwitchRequest>([]));
        services.AddSingleton<SwitchRequestQueue>();
        services.AddSingleton<SwitchRequestChecks>();
        services.AddSingleton<SwitchRequestBatch>();

        if (settings.Driver == KvmDriverKind.EspHome && settings.EspHome is { } credentials)
        {
            services.AddKeyedSingleton<IKvmDriver>(EspHomeDriver, (provider, _) => new EspHomeKvmDriver(
                credentials,
                EspHomeKvmDriver.CreateHandler(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<EspHomeKvmDriver>>()));
        }
        else if (settings.Driver == KvmDriverKind.EspHome)
        {
            services.AddKeyedSingleton<IKvmDriver, UnconfiguredEspHomeDriver>(EspHomeDriver);
        }
        else if (settings.Simulate)
        {
            services.AddKeyedSingleton<IKvmDriver>(EspHomeDriver, (provider, _) => InMemoryKvmDriver.Simulating(provider.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddKeyedSingleton<IKvmDriver, InMemoryKvmDriver>(EspHomeDriver);
        }

        services.AddSingleton<IKvmDriver>(provider => new RoutingKvmDriver(
            provider.GetRequiredKeyedService<IKvmDriver>(EspHomeDriver),
            provider.GetRequiredService<DeviceKvmDriver>()));

        services.AddEntityStorePersistence<KvmSwitch>(
            key: SnapshotKey,
            serialize: SwitchSnapshots.Write,
            deserialize: SwitchSnapshots.Read,
            mode: storage);
    }
}
