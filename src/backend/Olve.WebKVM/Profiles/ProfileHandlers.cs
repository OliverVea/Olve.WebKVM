using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Profiles;

// One handler class per contract operation, over an EntityStore<Profile>.
internal static class ProfileMapping
{
    public static Contract.Profile ToContract(this Profile profile) => new()
    {
        Id = profile.Id,
        Name = profile.Name,
        Inputs = [.. profile.Inputs.Select(i => new Contract.ProfileInput { SwitchId = i.SwitchId, Input = i.Input })],
    };

    public static IReadOnlyList<Contract.Problem> NotFound(Id<Profile> id)
    {
        ResultProblem[] problems = [new NotFoundProblem("Profile with id '{0}' was not found.", id.Value.Value)];
        return problems.ToContract();
    }
}

[OperationHandler]
public sealed class ListProfilesHandler(EntityStore<Profile> store) : Contract.IProfilesListHandler
{
    public Task<Contract.ProfilesListResponse> HandleAsync(Contract.ProfilesListRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.ProfilesListResponse>(new Contract.ProfilesListResponse.Ok(
            [.. store.List().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => p.ToContract())]));
}

[OperationHandler]
public sealed class GetProfileHandler(EntityStore<Profile> store) : Contract.IProfilesGetHandler
{
    public Task<Contract.ProfilesGetResponse> HandleAsync(Contract.ProfilesGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.ProfilesGetResponse>(store.TryGet(request.Id, out var profile) && profile is not null
            ? profile.ToContract()
            : new Contract.ProfilesGetResponse.NotFound(ProfileMapping.NotFound(request.Id)));
}

/// <summary>Creates a <see cref="Profile"/> with a fresh id; an entry the switches can't take answers 400.</summary>
[OperationHandler]
public sealed class CreateProfileHandler(EntityStore<Profile> store, EntityStore<KvmSwitch> switches) : Contract.IProfilesCreateHandler
{
    public Task<Contract.ProfilesCreateResponse> HandleAsync(Contract.ProfilesCreateRequest request, CancellationToken cancellationToken)
    {
        if (ProfileRequestValidator.Validate(request.Body, switches).TryPickProblems(out var problems))
        {
            return Task.FromResult<Contract.ProfilesCreateResponse>(new Contract.ProfilesCreateResponse.BadRequest(problems.ToContract()));
        }

        var profile = new Profile(
            Id.New<Profile>(),
            request.Body.Name.Trim(),
            [.. request.Body.Inputs.Select(i => new ProfileInput(i.SwitchId, i.Input))]);
        store.Set(profile);
        return Task.FromResult<Contract.ProfilesCreateResponse>(profile.ToContract());
    }
}

[OperationHandler]
public sealed class DeleteProfileHandler(EntityStore<Profile> store) : Contract.IProfilesDeleteHandler
{
    public Task<Contract.ProfilesDeleteResponse> HandleAsync(Contract.ProfilesDeleteRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.ProfilesDeleteResponse>(store.Delete(request.Id).WasNotFound
            ? new Contract.ProfilesDeleteResponse.NotFound(ProfileMapping.NotFound(request.Id))
            : new Contract.ProfilesDeleteResponse.Ok());
}

/// <summary>Sets every switch in the profile; any failed switch answers 400, the rest having switched.</summary>
[OperationHandler]
public sealed class ApplyProfileHandler(EntityStore<Profile> store, ProfileService profiles) : Contract.IProfilesApplyHandler
{
    public async Task<Contract.ProfilesApplyResponse> HandleAsync(Contract.ProfilesApplyRequest request, CancellationToken cancellationToken)
    {
        if (!store.TryGet(request.Id, out var profile) || profile is null)
        {
            return new Contract.ProfilesApplyResponse.NotFound(ProfileMapping.NotFound(request.Id));
        }

        return (await profiles.ApplyAsync(profile, cancellationToken)).TryPickProblems(out var problems, out var readings)
            ? new Contract.ProfilesApplyResponse.BadRequest(problems.ToContract())
            : new Contract.ProfileApplication { ProfileId = profile.Id, Switches = [.. readings.Select(r => r.ToContract())] };
    }
}
