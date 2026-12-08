using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Presets;

// One handler class per contract operation; the catalog checks and writes, the store's events publish.
internal static class PresetMapping
{
    public static Contract.Preset ToContract(this Preset preset) => new()
    {
        Id = preset.Id,
        Name = preset.Name,
        Inputs = preset.Inputs.ToContract(),
    };

    public static Preset ToPreset(this Contract.PresetSettings settings, Id<Preset> id) => new(id, settings.Name, settings.Inputs.ToTargets());

    public static IReadOnlyList<Contract.Problem> Missing(this TargetSetCatalog<Preset> catalog, Id<Preset> id)
    {
        ResultProblem[] problems = [catalog.NotFound(id)];
        return problems.ToContract();
    }
}

/// <summary>What <c>POST /api/presets</c> answered per <c>Idempotency-Key</c>.</summary>
public sealed class PresetCreateReplays(TimeProvider time) : CreateReplays<Contract.PresetsCreateResponse>(time);

[OperationHandler]
public sealed class ListPresetsHandler(TargetSetCatalog<Preset> catalog) : Contract.IPresetsListHandler
{
    public Task<Contract.PresetsListResponse> HandleAsync(Contract.PresetsListRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.PresetsListResponse>(new Contract.PresetsListResponse.Ok([.. catalog.List().Select(m => m.ToContract())]));
}

[OperationHandler]
public sealed class GetPresetHandler(TargetSetCatalog<Preset> catalog) : Contract.IPresetsGetHandler
{
    public Task<Contract.PresetsGetResponse> HandleAsync(Contract.PresetsGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.PresetsGetResponse>(catalog.Find(request.Id) is { } preset
            ? preset.ToContract()
            : new Contract.PresetsGetResponse.NotFound(catalog.Missing(request.Id)));
}

/// <summary>Adds a preset: 201 with its location, 400, 404 for an unknown switch, 409 for a taken name; replayed per Idempotency-Key.</summary>
[OperationHandler]
public sealed class CreatePresetHandler(TargetSetCatalog<Preset> catalog, PresetCreateReplays replays) : Contract.IPresetsCreateHandler
{
    public Task<Contract.PresetsCreateResponse> HandleAsync(Contract.PresetsCreateRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(replays.Answer(request.IdempotencyKey, () => Create(request.Body)));

    private Contract.PresetsCreateResponse Create(Contract.PresetSettings body)
    {
        if (catalog.Add(body.ToPreset(Id.New<Preset>())).TryPickProblems(out var problems, out var added))
        {
            return TargetMapping.Pick<Contract.PresetsCreateResponse>(
                problems,
                p => new Contract.PresetsCreateResponse.BadRequest(p),
                p => new Contract.PresetsCreateResponse.NotFound(p),
                p => new Contract.PresetsCreateResponse.Conflict(p));
        }

        return new Contract.PresetsCreateResponse.Created(added.ToContract(), $"/api/presets/{added.Id.Value.Value}");
    }
}

/// <summary>Replaces a preset: 200 with the preset, 400, 404 or 409.</summary>
[OperationHandler]
public sealed class UpdatePresetHandler(TargetSetCatalog<Preset> catalog) : Contract.IPresetsUpdateHandler
{
    public Task<Contract.PresetsUpdateResponse> HandleAsync(Contract.PresetsUpdateRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Replace(request.Body.ToPreset(request.Id)).TryPickProblems(out var problems, out var replaced))
        {
            return Task.FromResult(TargetMapping.Pick<Contract.PresetsUpdateResponse>(
                problems,
                p => new Contract.PresetsUpdateResponse.BadRequest(p),
                p => new Contract.PresetsUpdateResponse.NotFound(p),
                p => new Contract.PresetsUpdateResponse.Conflict(p)));
        }

        return Task.FromResult<Contract.PresetsUpdateResponse>(replaced.ToContract());
    }
}

/// <summary>Removes a preset: 204, or 404 when there is none.</summary>
[OperationHandler]
public sealed class DeletePresetHandler(TargetSetCatalog<Preset> catalog) : Contract.IPresetsDeleteHandler
{
    public Task<Contract.PresetsDeleteResponse> HandleAsync(Contract.PresetsDeleteRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.PresetsDeleteResponse>(catalog.Remove(request.Id).TryPickProblems(out var problems)
            ? new Contract.PresetsDeleteResponse.NotFound(problems.ToContract())
            : new Contract.PresetsDeleteResponse.NoContent());
}

/// <summary>Applies a preset: a request per switch it sets, all or none (<see cref="SwitchRequestBatch"/>).</summary>
[OperationHandler]
public sealed class RequestPresetHandler(TargetSetCatalog<Preset> catalog, SwitchRequestBatch batch) : Contract.IPresetsRequestHandler
{
    public Task<Contract.PresetsRequestResponse> HandleAsync(Contract.PresetsRequestRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Find(request.Id) is not { } preset)
        {
            return Task.FromResult<Contract.PresetsRequestResponse>(new Contract.PresetsRequestResponse.NotFound(catalog.Missing(request.Id)));
        }

        return Task.FromResult<Contract.PresetsRequestResponse>(
            batch.Request(preset.Inputs, new ResultProblem("Preset '{0}' sets no switch.", preset.Name)) switch
            {
                SwitchBatchOutcome.Accepted accepted => new Contract.PresetsRequestResponse.Accepted(accepted.Requests.ToReceipt()),
                SwitchBatchOutcome.Unavailable unavailable => new Contract.PresetsRequestResponse.ServiceUnavailable(
                    unavailable.Problems.ToContract(),
                    unavailable.RetryAfter),
                SwitchBatchOutcome.Invalid invalid => new Contract.PresetsRequestResponse.BadRequest(invalid.Problems.ToContract()),
                _ => throw new InvalidOperationException("An unknown batch outcome."),
            });
    }
}
