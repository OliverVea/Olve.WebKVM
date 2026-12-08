using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Stores;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Presets;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Stores;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Targets;

public static class TargetServices
{
    /// <summary>
    /// Machines and presets: their stores (persisted, <c>machines.json</c> and <c>presets.json</c>), the catalogs that
    /// write them, and <see cref="SwitchReferences"/>, which keeps them to the switches there are. Needs
    /// <see cref="KvmServices.AddKvmServices"/>.
    /// </summary>
    public static void AddTargetServices(this IServiceCollection services, StorageMode storage)
    {
        services.AddSingleton(new EntityStore<Machine>([]));
        services.AddSingleton(provider => new TargetSetCatalog<Machine>(
            provider.GetRequiredService<EntityStore<Machine>>(),
            provider.GetRequiredService<EntityStore<KvmSwitch>>(),
            "machine"));
        services.AddSingleton<MachineCreateReplays>();
        services.AddSingleton<SignalChecks>();
        services.AddEntityStorePersistence<Machine>(
            key: "machines.json",
            serialize: TargetSnapshots.Write,
            deserialize: TargetSnapshots.ReadMachines,
            mode: storage);

        services.AddSingleton(new EntityStore<Preset>([]));
        services.AddSingleton(provider => new TargetSetCatalog<Preset>(
            provider.GetRequiredService<EntityStore<Preset>>(),
            provider.GetRequiredService<EntityStore<KvmSwitch>>(),
            "preset"));
        services.AddSingleton<PresetCreateReplays>();
        services.AddEntityStorePersistence<Preset>(
            key: "presets.json",
            serialize: TargetSnapshots.Write,
            deserialize: TargetSnapshots.ReadPresets,
            mode: storage);

        services.AddSingleton<IAsyncOnStartup, SwitchReferences>();
    }
}
