using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Machines;

// One handler class per contract operation; the catalog checks and writes, the store's events publish.
internal static class MachineMapping
{
    public static Contract.Machine ToContract(this Machine machine, SignalChecks checks) => new()
    {
        Id = machine.Id,
        Name = machine.Name,
        Inputs = machine.Inputs.ToContract(),
        ExpectedSignals = machine.ExpectedSignals.ToContract(),
        SignalChecks = [.. checks.ForMachine(machine).Select(c => c.ToContract())],
    };

    /// <summary>
    /// The machine the settings describe. Absent expected signals keep <paramref name="current"/>'s, on the switches
    /// still in the inputs; a problem for expected signals that don't fit the inputs.
    /// </summary>
    public static Result<Machine> ToMachine(this Contract.MachineSettings settings, Id<Machine> id, Machine? current)
    {
        var machine = new Machine(id, settings.Name, settings.Inputs.ToTargets());
        if (settings.ExpectedSignals is null)
        {
            return current is null ? machine : machine with { ExpectedSignals = current.WithInputs(machine.Inputs).ExpectedSignals };
        }

        if (settings.ExpectedSignals.ToExpectedSignals(machine.Inputs).TryPickProblems(out var problems, out var expected))
        {
            return problems;
        }

        return machine with { ExpectedSignals = expected };
    }

    public static IReadOnlyList<Contract.Problem> Missing(this TargetSetCatalog<Machine> catalog, Id<Machine> id)
    {
        ResultProblem[] problems = [catalog.NotFound(id)];
        return problems.ToContract();
    }
}

/// <summary>What <c>POST /api/machines</c> answered per <c>Idempotency-Key</c>.</summary>
public sealed class MachineCreateReplays(TimeProvider time) : CreateReplays<Contract.MachinesCreateResponse>(time);

[OperationHandler]
public sealed class ListMachinesHandler(TargetSetCatalog<Machine> catalog, SignalChecks checks) : Contract.IMachinesListHandler
{
    public Task<Contract.MachinesListResponse> HandleAsync(Contract.MachinesListRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.MachinesListResponse>(new Contract.MachinesListResponse.Ok([.. catalog.List().Select(m => m.ToContract(checks))]));
}

[OperationHandler]
public sealed class GetMachineHandler(TargetSetCatalog<Machine> catalog, SignalChecks checks) : Contract.IMachinesGetHandler
{
    public Task<Contract.MachinesGetResponse> HandleAsync(Contract.MachinesGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.MachinesGetResponse>(catalog.Find(request.Id) is { } machine
            ? machine.ToContract(checks)
            : new Contract.MachinesGetResponse.NotFound(catalog.Missing(request.Id)));
}

/// <summary>Adds a machine: 201 with its location, 400, 404 for an unknown switch, 409 for a taken name; replayed per Idempotency-Key.</summary>
[OperationHandler]
public sealed class CreateMachineHandler(TargetSetCatalog<Machine> catalog, MachineCreateReplays replays, SignalChecks checks) : Contract.IMachinesCreateHandler
{
    public Task<Contract.MachinesCreateResponse> HandleAsync(Contract.MachinesCreateRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(replays.Answer(request.IdempotencyKey, () => Create(request.Body)));

    private Contract.MachinesCreateResponse Create(Contract.MachineSettings body)
    {
        if (body.ToMachine(Id.New<Machine>(), null).Bind(catalog.Add).TryPickProblems(out var problems, out var added))
        {
            return TargetMapping.Pick<Contract.MachinesCreateResponse>(
                problems,
                p => new Contract.MachinesCreateResponse.BadRequest(p),
                p => new Contract.MachinesCreateResponse.NotFound(p),
                p => new Contract.MachinesCreateResponse.Conflict(p));
        }

        return new Contract.MachinesCreateResponse.Created(added.ToContract(checks), $"/api/machines/{added.Id.Value.Value}");
    }
}

/// <summary>Replaces a machine: 200 with the machine, 400, 404 or 409.</summary>
[OperationHandler]
public sealed class UpdateMachineHandler(TargetSetCatalog<Machine> catalog, SignalChecks checks) : Contract.IMachinesUpdateHandler
{
    public Task<Contract.MachinesUpdateResponse> HandleAsync(Contract.MachinesUpdateRequest request, CancellationToken cancellationToken)
    {
        if (request.Body.ToMachine(request.Id, catalog.Find(request.Id)).Bind(catalog.Replace).TryPickProblems(out var problems, out var replaced))
        {
            return Task.FromResult(TargetMapping.Pick<Contract.MachinesUpdateResponse>(
                problems,
                p => new Contract.MachinesUpdateResponse.BadRequest(p),
                p => new Contract.MachinesUpdateResponse.NotFound(p),
                p => new Contract.MachinesUpdateResponse.Conflict(p)));
        }

        return Task.FromResult<Contract.MachinesUpdateResponse>(replaced.ToContract(checks));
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

/// <summary>
/// "Use current as expected": the machine's expected signal on each switch that shows its settled signal, from that
/// signal's known fields; 409 when no switch does.
/// </summary>
[OperationHandler]
public sealed class ExpectCurrentHandler(TargetSetCatalog<Machine> catalog, SignalChecks checks) : Contract.IMachinesExpectCurrentHandler
{
    public Task<Contract.MachinesExpectCurrentResponse> HandleAsync(Contract.MachinesExpectCurrentRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Find(request.Id) is not { } machine)
        {
            return Task.FromResult<Contract.MachinesExpectCurrentResponse>(new Contract.MachinesExpectCurrentResponse.NotFound(catalog.Missing(request.Id)));
        }

        var current = machine.Inputs
            .Select(t => (t.SwitchId, Live: checks.Settled(t.SwitchId, t.Input)))
            .Where(x => x.Live is not null)
            .Select(x => new MachineExpectedSignal(x.SwitchId, ExpectedSignal.From(x.Live!)))
            .Where(e => !e.Signal.IsEmpty)
            .ToList();
        if (current.Count == 0)
        {
            ResultProblem[] none =
            [
                new("Machine '{0}': no switch the machine sits on shows its signal now; switch to it and let its signal settle first.", machine.Name),
            ];
            return Task.FromResult<Contract.MachinesExpectCurrentResponse>(new Contract.MachinesExpectCurrentResponse.Conflict(none.ToContract()));
        }

        var expected = machine.ExpectedSignals.Where(e => current.All(c => c.SwitchId != e.SwitchId)).Concat(current)
            .OrderBy(e => machine.Inputs.ToList().FindIndex(t => t.SwitchId == e.SwitchId))
            .ToList();
        if (catalog.Replace(machine with { ExpectedSignals = expected }).TryPickProblems(out var problems, out var replaced))
        {
            // Removed meanwhile; a name or an input can't have become invalid, the machine being unchanged otherwise.
            return Task.FromResult<Contract.MachinesExpectCurrentResponse>(new Contract.MachinesExpectCurrentResponse.NotFound(problems.ToContract()));
        }

        return Task.FromResult<Contract.MachinesExpectCurrentResponse>(replaced.ToContract(checks));
    }
}
