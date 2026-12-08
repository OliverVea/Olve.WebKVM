using System.Diagnostics;
using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Stores;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Requests;

internal static class SwitchRequestMapping
{
    public static Contract.SwitchRequest ToContract(this SwitchRequest request) => new()
    {
        RequestId = request.Id,
        SwitchId = request.SwitchId,
        Input = request.Input,
        Status = request.Status switch
        {
            SwitchRequestStatus.Pending => Contract.SwitchRequestStatus.Pending,
            SwitchRequestStatus.Pressing => Contract.SwitchRequestStatus.Pressing,
            SwitchRequestStatus.Done => Contract.SwitchRequestStatus.Done,
            SwitchRequestStatus.Superseded => Contract.SwitchRequestStatus.Superseded,
            SwitchRequestStatus.Failed => Contract.SwitchRequestStatus.Failed,
            _ => throw new UnreachableException(),
        },
        Problem = request.Problem?.ToContract(),
        CreatedAt = request.CreatedAt,
        UpdatedAt = request.UpdatedAt,
    };
}

/// <summary>
/// Accepts a request to change input: 202 with its location whatever the switch is doing, once the switch exists,
/// has the input and can take it (<see cref="SwitchRequestChecks"/>). Nothing is created otherwise.
/// </summary>
[OperationHandler]
public sealed class RequestSwitchInputHandler(
    EntityStore<KvmSwitch> switches,
    SwitchService readings,
    SwitchReconnects reconnects,
    SwitchRequestQueue queue,
    TimeProvider time) : Contract.ISwitchesRequestHandler
{
    private readonly SwitchRequestChecks _checks = new(reconnects, time);

    public Task<Contract.SwitchesRequestResponse> HandleAsync(Contract.SwitchesRequestRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Handle(request));

    private Contract.SwitchesRequestResponse Handle(Contract.SwitchesRequestRequest request)
    {
        if (!switches.TryGet(request.Id, out var kvmSwitch) || kvmSwitch is null)
        {
            return new Contract.SwitchesRequestResponse.NotFound(SwitchMapping.NotFound(request.Id));
        }

        if (kvmSwitch.CheckInput(request.Body.Input).TryPickProblems(out var invalid))
        {
            return new Contract.SwitchesRequestResponse.BadRequest(invalid.ToContract());
        }

        if (_checks.Unavailable(readings.Read(kvmSwitch)) is { } unavailable)
        {
            ResultProblem[] problems = [unavailable.Problem];
            return new Contract.SwitchesRequestResponse.ServiceUnavailable(problems.ToContract(), unavailable.RetryAfter);
        }

        var accepted = queue.Accept(kvmSwitch, request.Body.Input);
        return new Contract.SwitchesRequestResponse.Accepted(
            new Contract.SwitchRequestReceipt { RequestId = accepted.Id },
            $"/api/switch-requests/{accepted.Id.Value.Value}");
    }
}

/// <summary>A request as it stands; 404 once unknown or past its retention.</summary>
[OperationHandler]
public sealed class GetSwitchRequestHandler(SwitchRequestQueue queue) : Contract.ISwitchRequestsGetHandler
{
    public Task<Contract.SwitchRequestsGetResponse> HandleAsync(Contract.SwitchRequestsGetRequest request, CancellationToken cancellationToken)
    {
        if (queue.Find(request.RequestId) is { } found)
        {
            return Task.FromResult<Contract.SwitchRequestsGetResponse>(found.ToContract());
        }

        ResultProblem[] problems = [new NotFoundProblem("Switch request with id '{0}' was not found.", request.RequestId.Value.Value)];
        return Task.FromResult<Contract.SwitchRequestsGetResponse>(new Contract.SwitchRequestsGetResponse.NotFound(problems.ToContract()));
    }
}
