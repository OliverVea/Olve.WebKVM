using Olve.Results;
using Olve.Utilities.Stores;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Profiles;

/// <summary>
/// The rules the contract can't state (it validates only the top-level body): a name that isn't only
/// whitespace, and each entry a known switch, named once, with an input it has.
/// </summary>
public static class ProfileRequestValidator
{
    public static Result Validate(Contract.ProfileRequest request, EntityStore<KvmSwitch> switches)
    {
        List<ResultProblem> problems = [];
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            problems.Add(new ResultProblem("'name' cannot be empty."));
        }

        foreach (var repeated in request.Inputs.GroupBy(i => i.SwitchId).Where(g => g.Count() > 1))
        {
            problems.Add(new ResultProblem("Switch '{0}' is in the profile more than once.", repeated.Key.Value.Value));
        }

        foreach (var entry in request.Inputs.DistinctBy(i => i.SwitchId))
        {
            if (!switches.TryGet(entry.SwitchId, out var kvmSwitch) || kvmSwitch is null)
            {
                problems.Add(new ResultProblem("Switch '{0}' does not exist.", entry.SwitchId.Value.Value));
            }
            else if (kvmSwitch.CheckInput(entry.Input).TryPickProblems(out var invalid))
            {
                problems.AddRange(invalid);
            }
        }

        return problems.Count == 0 ? Result.Success() : Result.Failure(problems);
    }
}
