using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;

namespace Olve.WebKVM.Switches;

/// <summary>
/// One switch, as <c>POST /api/switches</c> or device setup adds it and <c>PUT</c> replaces it; kept across restarts
/// with persistent storage. <see cref="Connection"/> is how the service reaches its XIAO; <see cref="ReadsState"/>
/// says whether that XIAO reports the switch's state. Its observed state is never stored.
/// </summary>
public sealed record KvmSwitch(Id<KvmSwitch> Id, string Key, string Name, int InputCount, SwitchConnection Connection, bool ReadsState)
    : IHasId<Id<KvmSwitch>>
{
    /// <summary>Whether the switch has <paramref name="input"/>; inputs are numbered from 1.</summary>
    public Result CheckInput(int input) =>
        input >= 1 && input <= InputCount
            ? Result.Success()
            : new ResultProblem("Switch '{0}' has inputs 1 to {1}, not {2}.", Key, InputCount, input);

    /// <summary>Whether <paramref name="other"/> is followed the same way: the same XIAO, reporting state or not.</summary>
    public bool SameLink(KvmSwitch other) => Connection == other.Connection && ReadsState == other.ReadsState;
}
