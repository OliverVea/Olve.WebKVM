namespace Olve.WebKVM.Stores;

public static class StorageServices
{
    /// <summary>
    /// Reads <c>Storage:Mode</c> and, for <see cref="StorageMode.Persistent"/>, registers the one
    /// <see cref="ISnapshotStore"/> every persisted store shares. In-memory by default; swap in another
    /// <see cref="ISnapshotStore"/> (S3, SQLite, …) here without touching the stores or handlers.
    /// </summary>
    public static StorageMode AddSnapshotStorage(this IServiceCollection services, IConfiguration configuration)
    {
        var mode = configuration.GetValue("Storage:Mode", StorageMode.Ephemeral);
        if (mode == StorageMode.Persistent)
        {
            var directory = configuration.GetValue<string>("Storage:Directory") ?? "data";
            services.AddSingleton<ISnapshotStore>(new FileSnapshotStore(directory));
        }

        return mode;
    }
}
