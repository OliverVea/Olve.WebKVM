using System.Diagnostics;
using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Drivers;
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
/// has the input and can take it: observed on (<see cref="SwitchService"/>, never a live read) or, for a switch that
/// doesn't report its state, connected to its XIAO. Nothing is created otherwise.
/// </summary>
[OperationHandler]
public sealed class RequestSwitchInputHandler(
    EntityStore<KvmSwitch> switches,
    SwitchService readings,
    SwitchReconnects reconnects,
    SwitchRequestQueue queue,
    TimeProvider time) : Contract.ISwitchesRequestHandler
{
    private const int StartingRetryAfterSeconds = 3;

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

        if (Unavailable(readings.Read(kvmSwitch)) is { } unavailable)
        {
            return unavailable;
        }

        var accepted = queue.Accept(kvmSwitch, request.Body.Input);
        return new Contract.SwitchesRequestResponse.Accepted(
            new Contract.SwitchRequestReceipt { RequestId = accepted.Id },
            $"/api/switch-requests/{accepted.Id.Value.Value}");
    }

    private Contract.SwitchesRequestResponse.ServiceUnavailable? Unavailable(SwitchReading reading)
    {
        if (!reading.Connected)
        {
            return NotAnswering(reading.Switch);
        }

        // A switch that doesn't report its state is unknown by design: connected is all it can show.
        if (!reading.Switch.ReadsState)
        {
            return null;
        }

        return reading.State?.Power switch
        {
            null => Answer(new ResultProblem("The XIAO of switch '{0}' has not reported the switch's state.", reading.Switch.Key)
            {
                Tags = ["xiao-unreachable"],
                IsRetryable = true,
            }, null),
            KvmPower.Off => Answer(new ResultProblem("Switch '{0}' is off.", reading.Switch.Key) { Tags = ["kvm-off"] }, null),
            KvmPower.Starting => Answer(new ResultProblem("Switch '{0}' is starting.", reading.Switch.Key)
            {
                Tags = ["kvm-starting"],
                IsRetryable = true,
            }, StartingRetryAfterSeconds),
            _ => null,
        };
    }

    private Contract.SwitchesRequestResponse.ServiceUnavailable NotAnswering(KvmSwitch kvmSwitch) =>
        Answer(new ResultProblem("The XIAO of switch '{0}' is not answering.", kvmSwitch.Key)
        {
            Tags = ["xiao-unreachable"],
            IsRetryable = true,
        }, SecondsToReconnect(kvmSwitch.Id));

    // Rounded up and at least 1; null before the first report or while a connect attempt is under way.
    private int? SecondsToReconnect(Id<KvmSwitch> switchId) =>
        reconnects.DueAt(switchId) is { } due ? Math.Max(1, (int)Math.Ceiling((due - time.GetUtcNow()).TotalSeconds)) : null;

    private static Contract.SwitchesRequestResponse.ServiceUnavailable Answer(ResultProblem problem, int? retryAfter) =>
        new([problem.ToContract()], retryAfter);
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
