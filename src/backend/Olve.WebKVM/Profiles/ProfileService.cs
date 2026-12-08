using Olve.Results;
using Olve.Utilities.Stores;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Profiles;

/// <summary>Applies profiles through <see cref="SwitchService"/>.</summary>
public sealed class ProfileService(EntityStore<KvmSwitch> switchStore, SwitchService switches)
{
    /// <summary>
    /// Sets each switch in the profile to its input, one after another. A failed switch doesn't stop the
    /// rest; the result then carries a problem per failure, the others having switched.
    /// </summary>
    public async Task<Result<IReadOnlyList<SwitchReading>>> ApplyAsync(Profile profile, CancellationToken cancellationToken)
    {
        List<SwitchReading> readings = [];
        List<ResultProblem> problems = [];
        foreach (var entry in profile.Inputs)
        {
            if (!switchStore.TryGet(entry.SwitchId, out var kvmSwitch) || kvmSwitch is null)
            {
                problems.Add(new ResultProblem("Switch '{0}' of the profile no longer exists.", entry.SwitchId.Value.Value));
                continue;
            }

            if ((await switches.SetInputAsync(kvmSwitch, entry.Input, cancellationToken)).TryPickProblems(out var failed, out var reading))
            {
                problems.AddRange(failed);
                continue;
            }

            readings.Add(reading);
        }

        return problems.Count == 0
            ? Result.Success<IReadOnlyList<SwitchReading>>(readings)
            : Result.Failure<IReadOnlyList<SwitchReading>>(problems);
    }
}
