using Olve.Utilities.AsyncOnStartup;

namespace Olve.WebKVM.Streaming;

public static class StreamingServices
{
    /// <summary>The live event stream: the broadcaster and the registration that feeds it from the stores.</summary>
    public static void AddStreamingServices(this IServiceCollection services)
    {
        services.AddSingleton<ChangeBroadcaster>();
        services.AddSingleton<IAsyncOnStartup, ChangeEventRegistration>();
    }
}
