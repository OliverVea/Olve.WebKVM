using System.Text.Json;
using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Stores;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Profiles;
using Olve.WebKVM.Stores;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Targets;

public static class TargetServices
{
    /// <summary>
    /// Machines and profiles: their stores (persisted, <c>machines.json</c> and <c>profiles.json</c>), the catalogs that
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
        services.AddEntityStorePersistence<Machine>(
            key: "machines.json",
            serialize: stored => JsonSerializer.SerializeToUtf8Bytes(stored, AppJsonContext.Default.IReadOnlyListMachine),
            deserialize: bytes => JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListMachine),
            mode: storage);

        services.AddSingleton(new EntityStore<Profile>([]));
        services.AddSingleton(provider => new TargetSetCatalog<Profile>(
            provider.GetRequiredService<EntityStore<Profile>>(),
            provider.GetRequiredService<EntityStore<KvmSwitch>>(),
            "profile"));
        services.AddSingleton<ProfileCreateReplays>();
        services.AddEntityStorePersistence<Profile>(
            key: "profiles.json",
            serialize: stored => JsonSerializer.SerializeToUtf8Bytes(stored, AppJsonContext.Default.IReadOnlyListProfile),
            deserialize: bytes => JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListProfile),
            mode: storage);

        services.AddSingleton<IAsyncOnStartup, SwitchReferences>();
    }
}
