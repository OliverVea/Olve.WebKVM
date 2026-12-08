using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Makes the switch store match <c>Kvm:Switches</c> once the persister has loaded it: a known key keeps
/// its id (so profiles still point at it) and takes the configured name and inputs; a new key gets a new
/// id; a key no longer configured is removed.
/// </summary>
public sealed class KvmSwitchSeeder(EntityStore<KvmSwitch> store, KvmSettings settings, ILogger<KvmSwitchSeeder> logger) : IAsyncOnStartup
{
    /// <inheritdoc />
    public int Priority => 0;

    /// <inheritdoc />
    public Task OnStartupAsync(CancellationToken cancellationToken)
    {
        var stored = store.List().ToList();
        foreach (var config in settings.Switches)
        {
            var existing = stored.FirstOrDefault(s => string.Equals(s.Key, config.Key, StringComparison.OrdinalIgnoreCase));
            store.Set(existing is null
                ? new KvmSwitch(Id.New<KvmSwitch>(), config.Key, config.Name, config.InputCount)
                : existing with { Key = config.Key, Name = config.Name, InputCount = config.InputCount });
        }

        foreach (var gone in stored.Where(s => settings.Find(s.Key) is null))
        {
            _ = store.Delete(gone.Id);
        }

        logger.LogInformation(
            "KVM driver {Driver} with {Count} switches: {Keys}",
            settings.Driver,
            settings.Switches.Count,
            string.Join(", ", settings.Switches.Select(s => s.Key)));
        return Task.CompletedTask;
    }
}
