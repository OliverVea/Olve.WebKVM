using Olve.Results;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>Reads and switches the configured switches through the <see cref="IKvmDriver"/>.</summary>
public sealed class SwitchService(EntityStore<KvmSwitch> store, IKvmDriver driver, ILogger<SwitchService> logger)
{
    /// <summary>Every switch with its active input, by key. Reads only; never presses a button.</summary>
    public async Task<IReadOnlyList<SwitchReading>> ListAsync(CancellationToken cancellationToken) =>
        await Task.WhenAll(store.List().OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => ReadAsync(s, cancellationToken)));

    /// <summary>The switch with its active input; a switch whose XIAO doesn't answer reads as null.</summary>
    public async Task<SwitchReading> ReadAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken)
    {
        if ((await driver.ReadStateAsync(kvmSwitch, cancellationToken)).TryPickProblems(out var problems, out var state))
        {
            logger.LogWarning("Switch {Key} did not answer: {Problems}", kvmSwitch.Key, problems);
            return new SwitchReading(kvmSwitch, null);
        }

        return new SwitchReading(kvmSwitch, state.ActiveInput);
    }

    /// <summary>Switches to <paramref name="input"/>, then reads the switch back.</summary>
    public async Task<Result<SwitchReading>> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken)
    {
        if (kvmSwitch.CheckInput(input).TryPickProblems(out var invalid))
        {
            return invalid;
        }

        if ((await driver.SetInputAsync(kvmSwitch, input, cancellationToken)).TryPickProblems(out var problems))
        {
            return problems;
        }

        return await ReadAsync(kvmSwitch, cancellationToken);
    }
}
