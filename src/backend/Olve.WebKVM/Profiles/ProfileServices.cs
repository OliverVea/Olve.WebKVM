using System.Text.Json;
using Olve.Utilities.Stores;
using Olve.WebKVM.Stores;

namespace Olve.WebKVM.Profiles;

public static class ProfileServices
{
    private const string SnapshotKey = "profiles.json";

    public static void AddProfileServices(this IServiceCollection services, StorageMode storage)
    {
        services.AddSingleton(new EntityStore<Profile>([]));
        services.AddSingleton<ProfileService>();

        services.AddEntityStorePersistence<Profile>(
            key: SnapshotKey,
            serialize: profiles => JsonSerializer.SerializeToUtf8Bytes(profiles, AppJsonContext.Default.IReadOnlyListProfile),
            deserialize: bytes => JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListProfile),
            mode: storage);
    }
}
