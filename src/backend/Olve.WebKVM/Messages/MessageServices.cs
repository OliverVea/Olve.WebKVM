using System.Text.Json;
using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Stores;
using Olve.WebKVM.Stores;

namespace Olve.WebKVM.Messages;

public static class MessageServices
{
    private const string SnapshotKey = "messages.json";

    public static void AddMessageServices(this IServiceCollection services, StorageMode storage)
    {
        services.AddSingleton(new EntityStore<Message>([]));
        services.AddSingleton<IAsyncOnStartup, MessageSeeder>();

        services.AddEntityStorePersistence<Message>(
            key: SnapshotKey,
            serialize: messages => JsonSerializer.SerializeToUtf8Bytes(messages, AppJsonContext.Default.IReadOnlyListMessage),
            deserialize: bytes => JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListMessage),
            mode: storage);
    }
}
