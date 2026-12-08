using Olve.Results;
using Olve.Utilities.Stores;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Requests;

/// <summary>What <see cref="SwitchRequestBatch.Request"/> made of a set of switch inputs.</summary>
public abstract record SwitchBatchOutcome
{
    /// <summary>One request per switch, in the order given.</summary>
    public sealed record Accepted(IReadOnlyList<SwitchRequest> Requests) : SwitchBatchOutcome;

    /// <summary>Nothing to ask, a switch that is gone or an input it doesn't have.</summary>
    public sealed record Invalid(IReadOnlyList<ResultProblem> Problems) : SwitchBatchOutcome;

    /// <summary>A switch can't take a request now: a problem per such switch, the longest wait when every one is known.</summary>
    public sealed record Unavailable(IReadOnlyList<ResultProblem> Problems, int? RetryAfter) : SwitchBatchOutcome;
}

/// <summary>
/// Asks several switches to change input at once, all or none: a machine's "Switch all here" and a profile's apply.
/// Every switch is checked first (<see cref="SwitchRequestChecks"/>); only when every one can take it is a request
/// accepted per switch, each pressed by its switch's own queue, so the switches press in parallel.
/// </summary>
public sealed class SwitchRequestBatch(
    EntityStore<KvmSwitch> switches,
    SwitchService readings,
    SwitchRequestChecks checks,
    SwitchRequestQueue queue)
{
    public SwitchBatchOutcome Request(IReadOnlyList<SwitchTarget> targets, ResultProblem nothingToAsk)
    {
        if (targets.Count == 0)
        {
            return new SwitchBatchOutcome.Invalid([nothingToAsk]);
        }

        List<ResultProblem> invalid = [];
        List<KvmSwitch> found = [];
        foreach (var target in targets)
        {
            if (!switches.TryGet(target.SwitchId, out var kvmSwitch) || kvmSwitch is null)
            {
                invalid.Add(SwitchCatalog.NotFound(target.SwitchId));
                continue;
            }

            if (kvmSwitch.CheckInput(target.Input).TryPickProblems(out var problems))
            {
                invalid.AddRange(problems);
            }

            found.Add(kvmSwitch);
        }

        if (invalid.Count > 0)
        {
            return new SwitchBatchOutcome.Invalid(invalid);
        }

        var unavailable = found.Select(s => checks.Unavailable(readings.Read(s))).OfType<SwitchUnavailable>().ToList();
        if (unavailable.Count > 0)
        {
            var retryAfter = unavailable.All(u => u.RetryAfter is not null) ? unavailable.Max(u => u.RetryAfter) : null;
            return new SwitchBatchOutcome.Unavailable([.. unavailable.Select(u => u.Problem)], retryAfter);
        }

        return new SwitchBatchOutcome.Accepted([.. found.Zip(targets, (s, t) => queue.Accept(s, t.Input))]);
    }
}
