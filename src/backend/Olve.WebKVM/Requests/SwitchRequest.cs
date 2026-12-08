using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Requests;

/// <summary>A request to change a switch's input. Memory only: a press never survives a restart.</summary>
public sealed record SwitchRequest(
    Id<SwitchRequest> Id,
    Id<KvmSwitch> SwitchId,
    int Input,
    SwitchRequestStatus Status,
    ResultProblem? Problem,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt) : IHasId<Id<SwitchRequest>>
{
    public bool IsFinished => Status is SwitchRequestStatus.Done or SwitchRequestStatus.Superseded or SwitchRequestStatus.Failed;
}
