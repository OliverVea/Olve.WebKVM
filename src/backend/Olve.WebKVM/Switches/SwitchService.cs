using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>Reads the configured switches through the <see cref="IKvmDriver"/>. Reads only; never presses.</summary>
public sealed class SwitchService(EntityStore<KvmSwitch> store, IKvmDriver driver, ILogger<SwitchService> logger)
{
    /// <summary>Every switch with its state, by key.</summary>
    public async Task<IReadOnlyList<SwitchReading>> ListAsync(CancellationToken cancellationToken) =>
        await Task.WhenAll(store.List().OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => ReadAsync(s, cancellationToken)));

    /// <summary>The switch with its state; a switch whose XIAO doesn't answer reads as null.</summary>
    public async Task<SwitchReading> ReadAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken)
    {
        if ((await driver.ReadStateAsync(kvmSwitch, cancellationToken)).TryPickProblems(out var problems, out var state))
        {
            logger.LogWarning("Switch {Key} did not answer: {Problems}", kvmSwitch.Key, problems);
            return new SwitchReading(kvmSwitch, null);
        }

        return new SwitchReading(kvmSwitch, state);
    }
}
