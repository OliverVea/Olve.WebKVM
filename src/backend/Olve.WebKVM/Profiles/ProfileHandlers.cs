using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Profiles;

// One handler class per contract operation; the catalog checks and writes, the store's events publish.
internal static class ProfileMapping
{
    public static Contract.Profile ToContract(this Profile profile) => new()
    {
        Id = profile.Id,
        Name = profile.Name,
        Inputs = profile.Inputs.ToContract(),
    };

    public static Profile ToProfile(this Contract.ProfileSettings settings, Id<Profile> id) => new(id, settings.Name, settings.Inputs.ToTargets());

    public static IReadOnlyList<Contract.Problem> Missing(this TargetSetCatalog<Profile> catalog, Id<Profile> id)
    {
        ResultProblem[] problems = [catalog.NotFound(id)];
        return problems.ToContract();
    }
}

/// <summary>What <c>POST /api/profiles</c> answered per <c>Idempotency-Key</c>.</summary>
public sealed class ProfileCreateReplays(TimeProvider time) : CreateReplays<Contract.ProfilesCreateResponse>(time);

[OperationHandler]
public sealed class ListProfilesHandler(TargetSetCatalog<Profile> catalog) : Contract.IProfilesListHandler
{
    public Task<Contract.ProfilesListResponse> HandleAsync(Contract.ProfilesListRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.ProfilesListResponse>(new Contract.ProfilesListResponse.Ok([.. catalog.List().Select(m => m.ToContract())]));
}

[OperationHandler]
public sealed class GetProfileHandler(TargetSetCatalog<Profile> catalog) : Contract.IProfilesGetHandler
{
    public Task<Contract.ProfilesGetResponse> HandleAsync(Contract.ProfilesGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.ProfilesGetResponse>(catalog.Find(request.Id) is { } profile
            ? profile.ToContract()
            : new Contract.ProfilesGetResponse.NotFound(catalog.Missing(request.Id)));
}

/// <summary>Adds a profile: 201 with its location, 400, 404 for an unknown switch, 409 for a taken name; replayed per Idempotency-Key.</summary>
[OperationHandler]
public sealed class CreateProfileHandler(TargetSetCatalog<Profile> catalog, ProfileCreateReplays replays) : Contract.IProfilesCreateHandler
{
    public Task<Contract.ProfilesCreateResponse> HandleAsync(Contract.ProfilesCreateRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(replays.Answer(request.IdempotencyKey, () => Create(request.Body)));

    private Contract.ProfilesCreateResponse Create(Contract.ProfileSettings body)
    {
        if (catalog.Add(body.ToProfile(Id.New<Profile>())).TryPickProblems(out var problems, out var added))
        {
            return TargetMapping.Pick<Contract.ProfilesCreateResponse>(
                problems,
                p => new Contract.ProfilesCreateResponse.BadRequest(p),
                p => new Contract.ProfilesCreateResponse.NotFound(p),
                p => new Contract.ProfilesCreateResponse.Conflict(p));
        }

        return new Contract.ProfilesCreateResponse.Created(added.ToContract(), $"/api/profiles/{added.Id.Value.Value}");
    }
}

/// <summary>Replaces a profile: 200 with the profile, 400, 404 or 409.</summary>
[OperationHandler]
public sealed class UpdateProfileHandler(TargetSetCatalog<Profile> catalog) : Contract.IProfilesUpdateHandler
{
    public Task<Contract.ProfilesUpdateResponse> HandleAsync(Contract.ProfilesUpdateRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Replace(request.Body.ToProfile(request.Id)).TryPickProblems(out var problems, out var replaced))
        {
            return Task.FromResult(TargetMapping.Pick<Contract.ProfilesUpdateResponse>(
                problems,
                p => new Contract.ProfilesUpdateResponse.BadRequest(p),
                p => new Contract.ProfilesUpdateResponse.NotFound(p),
                p => new Contract.ProfilesUpdateResponse.Conflict(p)));
        }

        return Task.FromResult<Contract.ProfilesUpdateResponse>(replaced.ToContract());
    }
}

/// <summary>Removes a profile: 204, or 404 when there is none.</summary>
[OperationHandler]
public sealed class DeleteProfileHandler(TargetSetCatalog<Profile> catalog) : Contract.IProfilesDeleteHandler
{
    public Task<Contract.ProfilesDeleteResponse> HandleAsync(Contract.ProfilesDeleteRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.ProfilesDeleteResponse>(catalog.Remove(request.Id).TryPickProblems(out var problems)
            ? new Contract.ProfilesDeleteResponse.NotFound(problems.ToContract())
            : new Contract.ProfilesDeleteResponse.NoContent());
}

/// <summary>Applies a profile: a request per switch it sets, all or none (<see cref="SwitchRequestBatch"/>).</summary>
[OperationHandler]
public sealed class RequestProfileHandler(TargetSetCatalog<Profile> catalog, SwitchRequestBatch batch) : Contract.IProfilesRequestHandler
{
    public Task<Contract.ProfilesRequestResponse> HandleAsync(Contract.ProfilesRequestRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Find(request.Id) is not { } profile)
        {
            return Task.FromResult<Contract.ProfilesRequestResponse>(new Contract.ProfilesRequestResponse.NotFound(catalog.Missing(request.Id)));
        }

        return Task.FromResult<Contract.ProfilesRequestResponse>(
            batch.Request(profile.Inputs, new ResultProblem("Profile '{0}' sets no switch.", profile.Name)) switch
            {
                SwitchBatchOutcome.Accepted accepted => new Contract.ProfilesRequestResponse.Accepted(accepted.Requests.ToReceipt()),
                SwitchBatchOutcome.Unavailable unavailable => new Contract.ProfilesRequestResponse.ServiceUnavailable(
                    unavailable.Problems.ToContract(),
                    unavailable.RetryAfter),
                SwitchBatchOutcome.Invalid invalid => new Contract.ProfilesRequestResponse.BadRequest(invalid.Problems.ToContract()),
                _ => throw new InvalidOperationException("An unknown batch outcome."),
            });
    }
}
