using System.Text.RegularExpressions;
using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

// One handler class per contract operation. The store holds the switches as configured through the API; their state
// is the one SwitchMonitor last observed, never read from a XIAO on a request and never persisted.
internal static partial class SwitchMapping
{
    public static Contract.KvmSwitch ToContract(this SwitchReading reading) => new()
    {
        Id = reading.Switch.Id,
        Key = reading.Switch.Key,
        Name = reading.Switch.Name,
        InputCount = reading.Switch.InputCount,
        Address = reading.Switch.Address.OriginalString,
        ReadsState = reading.Switch.ReadsState,
        State = !reading.Connected
            ? Contract.SwitchState.Unavailable
            : reading.State?.Power switch
            {
                KvmPower.Starting => Contract.SwitchState.Starting,
                KvmPower.On => Contract.SwitchState.On,
                KvmPower.Off => Contract.SwitchState.Off,
                _ => Contract.SwitchState.Unknown,
            },
        ActiveInput = reading is { Connected: true, State: { Power: KvmPower.On } on } ? on.ActiveInput : null,
    };

    /// <summary>
    /// The switch the settings describe, under <paramref name="id"/>. Checks what the contract states but its generated
    /// validator, which has already run, doesn't: the key's and the address's patterns.
    /// </summary>
    public static Result<KvmSwitch> ToSwitch(this Contract.SwitchSettings settings, Id<KvmSwitch> id)
    {
        Uri? address = null;
        var checks = Result.Concat(
        [
            KeyPattern().IsMatch(settings.Key)
                ? Result.Success()
                : new ResultProblem("'key' must be lowercase letters, digits and dashes, starting with a letter or digit, at most 40 characters."),
            AddressPattern().IsMatch(settings.Address) && Uri.TryCreate(settings.Address, UriKind.Absolute, out address)
                ? Result.Success()
                : new ResultProblem("'address' must be an http or https URL with a host and an optional port only, e.g. http://192.0.2.10."),
        ]);
        if (checks.TryPickProblems(out var problems))
        {
            return problems;
        }

        return new KvmSwitch(id, settings.Key, settings.Name, settings.InputCount, address!, settings.ReadsState);
    }

    public static IReadOnlyList<Contract.Problem> NotFound(Id<KvmSwitch> id)
    {
        ResultProblem[] problems = [SwitchCatalog.NotFound(id)];
        return problems.ToContract();
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex KeyPattern();

    // A scheme, a host and an optional port: no path, query, fragment or user info.
    [GeneratedRegex(@"^https?://[^\s/?#@]+/?$")]
    private static partial Regex AddressPattern();
}

[OperationHandler]
public sealed class ListSwitchesHandler(SwitchService switches) : Contract.ISwitchesListHandler
{
    public Task<Contract.SwitchesListResponse> HandleAsync(Contract.SwitchesListRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.SwitchesListResponse>(new Contract.SwitchesListResponse.Ok([.. switches.List().Select(r => r.ToContract())]));
}

[OperationHandler]
public sealed class GetSwitchHandler(EntityStore<KvmSwitch> store, SwitchService switches) : Contract.ISwitchesGetHandler
{
    public Task<Contract.SwitchesGetResponse> HandleAsync(Contract.SwitchesGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.SwitchesGetResponse>(store.TryGet(request.Id, out var kvmSwitch) && kvmSwitch is not null
            ? switches.Read(kvmSwitch).ToContract()
            : new Contract.SwitchesGetResponse.NotFound(SwitchMapping.NotFound(request.Id)));
}

/// <summary>Adds a switch: 201 with its location, 400 for invalid settings, 409 for a taken key; replayed per Idempotency-Key.</summary>
[OperationHandler]
public sealed class CreateSwitchHandler(SwitchCatalog catalog, SwitchService switches, SwitchCreateReplays replays) : Contract.ISwitchesCreateHandler
{
    public Task<Contract.SwitchesCreateResponse> HandleAsync(Contract.SwitchesCreateRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(replays.Answer(request.IdempotencyKey, () => Create(request.Body)));

    private Contract.SwitchesCreateResponse Create(Contract.SwitchSettings settings)
    {
        if (settings.ToSwitch(Id.New<KvmSwitch>()).TryPickProblems(out var invalid, out var kvmSwitch))
        {
            return new Contract.SwitchesCreateResponse.BadRequest(invalid.ToContract());
        }

        if (catalog.Add(kvmSwitch).TryPickProblems(out var problems, out var added))
        {
            return new Contract.SwitchesCreateResponse.Conflict(problems.ToContract());
        }

        return new Contract.SwitchesCreateResponse.Created(
            switches.Read(added).ToContract(),
            $"/api/switches/{added.Id.Value.Value}");
    }
}

/// <summary>Replaces a switch's configuration: 200 with the switch, 400, 404 or 409.</summary>
[OperationHandler]
public sealed class UpdateSwitchHandler(SwitchCatalog catalog, SwitchService switches) : Contract.ISwitchesUpdateHandler
{
    public Task<Contract.SwitchesUpdateResponse> HandleAsync(Contract.SwitchesUpdateRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Update(request));

    private Contract.SwitchesUpdateResponse Update(Contract.SwitchesUpdateRequest request)
    {
        if (request.Body.ToSwitch(request.Id).TryPickProblems(out var invalid, out var kvmSwitch))
        {
            return new Contract.SwitchesUpdateResponse.BadRequest(invalid.ToContract());
        }

        if (catalog.Replace(kvmSwitch).TryPickProblems(out var problems, out var replaced))
        {
            return problems.TryPickProblem<NotFoundProblem>(out _)
                ? new Contract.SwitchesUpdateResponse.NotFound(problems.ToContract())
                : new Contract.SwitchesUpdateResponse.Conflict(problems.ToContract());
        }

        return switches.Read(replaced).ToContract();
    }
}

/// <summary>Removes a switch: 204, or 404 when there is none (a repeat included).</summary>
[OperationHandler]
public sealed class DeleteSwitchHandler(SwitchCatalog catalog) : Contract.ISwitchesDeleteHandler
{
    public Task<Contract.SwitchesDeleteResponse> HandleAsync(Contract.SwitchesDeleteRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.SwitchesDeleteResponse>(catalog.Remove(request.Id).TryPickProblems(out var problems)
            ? new Contract.SwitchesDeleteResponse.NotFound(problems.ToContract())
            : new Contract.SwitchesDeleteResponse.NoContent());
}
