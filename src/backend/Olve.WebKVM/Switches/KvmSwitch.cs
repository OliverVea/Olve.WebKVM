using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;

namespace Olve.WebKVM.Switches;

/// <summary>
/// One configured switch. <see cref="Key"/> ties it to its <c>Kvm:Switches:&lt;key&gt;</c> config; the id
/// is kept across restarts (with persistent storage). Its observed state is never stored.
/// </summary>
public sealed record KvmSwitch(Id<KvmSwitch> Id, string Key, string Name, int InputCount) : IHasId<Id<KvmSwitch>>
{
    /// <summary>Whether the switch has <paramref name="input"/>; inputs are numbered from 1.</summary>
    public Result CheckInput(int input) =>
        input >= 1 && input <= InputCount
            ? Result.Success()
            : new ResultProblem("Switch '{0}' has inputs 1 to {1}, not {2}.", Key, InputCount, input);
}
