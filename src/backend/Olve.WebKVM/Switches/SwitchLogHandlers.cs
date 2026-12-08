using System.Diagnostics;
using Olve.TypeSpec;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

internal static class SwitchLogMapping
{
    public static Contract.SwitchLogLine ToContract(this SwitchLogEntry entry) => new()
    {
        Id = entry.Id,
        Source = entry.Source switch
        {
            KvmLogSource.Serial => Contract.SwitchLogSource.Serial,
            KvmLogSource.Xiao => Contract.SwitchLogSource.Xiao,
            _ => throw new UnreachableException(),
        },
        Text = entry.Text,
        ReceivedAt = entry.ReceivedAt,
    };
}

/// <summary>A switch's log as kept (<see cref="SwitchLogs"/>), or the lines after <c>after</c>; 404 for an unknown switch.</summary>
[OperationHandler]
public sealed class GetSwitchLogHandler(EntityStore<KvmSwitch> switches, SwitchLogs logs) : Contract.ISwitchLogsGetHandler
{
    public Task<Contract.SwitchLogsGetResponse> HandleAsync(Contract.SwitchLogsGetRequest request, CancellationToken cancellationToken)
    {
        if (!switches.Contains(request.Id))
        {
            return Task.FromResult<Contract.SwitchLogsGetResponse>(new Contract.SwitchLogsGetResponse.NotFound(SwitchMapping.NotFound(request.Id)));
        }

        var (lines, complete) = logs.Read(request.Id, request.After);
        return Task.FromResult<Contract.SwitchLogsGetResponse>(new Contract.SwitchLog
        {
            Lines = [.. lines.Select(l => l.ToContract())],
            Complete = complete,
        });
    }
}
