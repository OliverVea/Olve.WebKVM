using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Machines;

// One handler class per contract operation; the catalog checks and writes, the store's events publish.
internal static class MachineMapping
{
    public static Contract.Machine ToContract(this Machine machine) => new()
    {
        Id = machine.Id,
        Name = machine.Name,
        Inputs = machine.Inputs.ToContract(),
    };

    public static Machine ToMachine(this Contract.MachineSettings settings, Id<Machine> id) => new(id, settings.Name, settings.Inputs.ToTargets());

    public static IReadOnlyList<Contract.Problem> Missing(this TargetSetCatalog<Machine> catalog, Id<Machine> id)
    {
        ResultProblem[] problems = [catalog.NotFound(id)];
        return problems.ToContract();
    }
}

/// <summary>What <c>POST /api/machines</c> answered per <c>Idempotency-Key</c>.</summary>
public sealed class MachineCreateReplays(TimeProvider time) : CreateReplays<Contract.MachinesCreateResponse>(time);

[OperationHandler]
public sealed class ListMachinesHandler(TargetSetCatalog<Machine> catalog) : Contract.IMachinesListHandler
{
    public Task<Contract.MachinesListResponse> HandleAsync(Contract.MachinesListRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.MachinesListResponse>(new Contract.MachinesListResponse.Ok([.. catalog.List().Select(m => m.ToContract())]));
}

[OperationHandler]
public sealed class GetMachineHandler(TargetSetCatalog<Machine> catalog) : Contract.IMachinesGetHandler
{
    public Task<Contract.MachinesGetResponse> HandleAsync(Contract.MachinesGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.MachinesGetResponse>(catalog.Find(request.Id) is { } machine
            ? machine.ToContract()
            : new Contract.MachinesGetResponse.NotFound(catalog.Missing(request.Id)));
}

/// <summary>Adds a machine: 201 with its location, 400, 404 for an unknown switch, 409 for a taken name; replayed per Idempotency-Key.</summary>
[OperationHandler]
public sealed class CreateMachineHandler(TargetSetCatalog<Machine> catalog, MachineCreateReplays replays) : Contract.IMachinesCreateHandler
{
    public Task<Contract.MachinesCreateResponse> HandleAsync(Contract.MachinesCreateRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(replays.Answer(request.IdempotencyKey, () => Create(request.Body)));

    private Contract.MachinesCreateResponse Create(Contract.MachineSettings body)
    {
        if (catalog.Add(body.ToMachine(Id.New<Machine>())).TryPickProblems(out var problems, out var added))
        {
            return TargetMapping.Pick<Contract.MachinesCreateResponse>(
                problems,
                p => new Contract.MachinesCreateResponse.BadRequest(p),
                p => new Contract.MachinesCreateResponse.NotFound(p),
                p => new Contract.MachinesCreateResponse.Conflict(p));
        }

        return new Contract.MachinesCreateResponse.Created(added.ToContract(), $"/api/machines/{added.Id.Value.Value}");
    }
}

/// <summary>Replaces a machine: 200 with the machine, 400, 404 or 409.</summary>
[OperationHandler]
public sealed class UpdateMachineHandler(TargetSetCatalog<Machine> catalog) : Contract.IMachinesUpdateHandler
{
    public Task<Contract.MachinesUpdateResponse> HandleAsync(Contract.MachinesUpdateRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Replace(request.Body.ToMachine(request.Id)).TryPickProblems(out var problems, out var replaced))
        {
            return Task.FromResult(TargetMapping.Pick<Contract.MachinesUpdateResponse>(
                problems,
                p => new Contract.MachinesUpdateResponse.BadRequest(p),
                p => new Contract.MachinesUpdateResponse.NotFound(p),
                p => new Contract.MachinesUpdateResponse.Conflict(p)));
        }

        return Task.FromResult<Contract.MachinesUpdateResponse>(replaced.ToContract());
    }
}

/// <summary>Removes a machine: 204, or 404 when there is none.</summary>
[OperationHandler]
public sealed class DeleteMachineHandler(TargetSetCatalog<Machine> catalog) : Contract.IMachinesDeleteHandler
{
    public Task<Contract.MachinesDeleteResponse> HandleAsync(Contract.MachinesDeleteRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.MachinesDeleteResponse>(catalog.Remove(request.Id).TryPickProblems(out var problems)
            ? new Contract.MachinesDeleteResponse.NotFound(problems.ToContract())
            : new Contract.MachinesDeleteResponse.NoContent());
}

/// <summary>"Switch all here": a request per switch the machine sits on, all or none (<see cref="SwitchRequestBatch"/>).</summary>
[OperationHandler]
public sealed class RequestMachineHandler(TargetSetCatalog<Machine> catalog, SwitchRequestBatch batch) : Contract.IMachinesRequestHandler
{
    public Task<Contract.MachinesRequestResponse> HandleAsync(Contract.MachinesRequestRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Find(request.Id) is not { } machine)
        {
            return Task.FromResult<Contract.MachinesRequestResponse>(new Contract.MachinesRequestResponse.NotFound(catalog.Missing(request.Id)));
        }

        return Task.FromResult<Contract.MachinesRequestResponse>(
            batch.Request(machine.Inputs, new ResultProblem("Machine '{0}' sits on no switch.", machine.Name)) switch
            {
                SwitchBatchOutcome.Accepted accepted => new Contract.MachinesRequestResponse.Accepted(accepted.Requests.ToReceipt()),
                SwitchBatchOutcome.Unavailable unavailable => new Contract.MachinesRequestResponse.ServiceUnavailable(
                    unavailable.Problems.ToContract(),
                    unavailable.RetryAfter),
                SwitchBatchOutcome.Invalid invalid => new Contract.MachinesRequestResponse.BadRequest(invalid.Problems.ToContract()),
                _ => throw new InvalidOperationException("An unknown batch outcome."),
            });
    }
}
