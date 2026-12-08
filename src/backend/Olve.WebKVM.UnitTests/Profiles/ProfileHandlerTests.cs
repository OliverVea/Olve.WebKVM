using Microsoft.Extensions.Logging.Abstractions;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Profiles;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Profiles;

public class ProfileHandlerTests
{
    private static readonly KvmSwitch Kvm1 = new(Id.New<KvmSwitch>(), "kvm-1", "HDMI KVM 1", 4);
    private static readonly KvmSwitch Kvm2 = new(Id.New<KvmSwitch>(), "kvm-2", "HDMI KVM 2", 4);

    private readonly EntityStore<KvmSwitch> _switches = new([Kvm1, Kvm2]);
    private readonly EntityStore<Profile> _profiles = new([]);
    private readonly InMemoryKvmDriver _driver = new();

    private ProfileService Service() =>
        new(_switches, new SwitchService(_switches, _driver, NullLogger<SwitchService>.Instance));

    private static Contract.ProfileRequest Body(params (Id<KvmSwitch> Switch, int Input)[] inputs) => new()
    {
        Name = "Work",
        Inputs = [.. inputs.Select(i => new Contract.ProfileInput { SwitchId = i.Switch, Input = i.Input })],
    };

    private async Task<IReadOnlyList<Contract.Problem>> CreateRejected(Contract.ProfileRequest body)
    {
        var result = await new CreateProfileHandler(_profiles, _switches).HandleAsync(new Contract.ProfilesCreateRequest(body), CancellationToken.None);
        return ((Contract.ProfilesCreateResponse.BadRequest)result).Body;
    }

    [Test]
    public async Task Create_StoresTheProfile()
    {
        var result = await new CreateProfileHandler(_profiles, _switches)
            .HandleAsync(new Contract.ProfilesCreateRequest(Body((Kvm1.Id, 2), (Kvm2.Id, 3))), CancellationToken.None);

        await Assert.That(((Contract.ProfilesCreateResponse.Ok)result).Body.Inputs.Count).IsEqualTo(2);
        await Assert.That(_profiles.List().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Create_SwitchNamedTwice_AnswersBadRequest()
    {
        var problems = await CreateRejected(Body((Kvm1.Id, 1), (Kvm1.Id, 2)));

        await Assert.That(problems.Single().Message).IsEqualTo($"Switch '{Kvm1.Id.Value.Value}' is in the profile more than once.");
    }

    [Test]
    public async Task Create_UnknownSwitch_AnswersBadRequest()
    {
        var unknown = Id.New<KvmSwitch>();

        var problems = await CreateRejected(Body((unknown, 1)));

        await Assert.That(problems.Single().Message).IsEqualTo($"Switch '{unknown.Value.Value}' does not exist.");
    }

    [Test]
    public async Task Create_InputTheSwitchLacks_AnswersBadRequest()
    {
        var problems = await CreateRejected(Body((Kvm2.Id, 5)));

        await Assert.That(problems.Single().Message).IsEqualTo("Switch 'kvm-2' has inputs 1 to 4, not 5.");
    }

    [Test]
    public async Task Apply_SetsEverySwitchInTheProfile()
    {
        var profile = new Profile(Id.New<Profile>(), "Work", [new ProfileInput(Kvm1.Id, 2), new ProfileInput(Kvm2.Id, 3)]);
        _profiles.Set(profile);

        var result = await new ApplyProfileHandler(_profiles, Service()).HandleAsync(new Contract.ProfilesApplyRequest(profile.Id), CancellationToken.None);

        var applied = ((Contract.ProfilesApplyResponse.Ok)result).Body;
        await Assert.That(applied.Switches.Select(s => s.ActiveInput)).IsEquivalentTo(new int?[] { 2, 3 });
    }

    [Test]
    public async Task Apply_OneSwitchFails_SwitchesTheRestAndAnswersBadRequest()
    {
        var profile = new Profile(Id.New<Profile>(), "Work", [new ProfileInput(Kvm1.Id, 5), new ProfileInput(Kvm2.Id, 3)]);
        _profiles.Set(profile);

        var result = await new ApplyProfileHandler(_profiles, Service()).HandleAsync(new Contract.ProfilesApplyRequest(profile.Id), CancellationToken.None);

        var problems = ((Contract.ProfilesApplyResponse.BadRequest)result).Body;
        await Assert.That(problems.Single().Message).IsEqualTo("Switch 'kvm-1' has inputs 1 to 4, not 5.");
        var kvm2 = await _driver.ReadStateAsync(Kvm2, CancellationToken.None);
        await Assert.That(kvm2.TryPickProblems(out _, out var state) ? null : (int?)state.ActiveInput).IsEqualTo(3);
    }

    [Test]
    public async Task Apply_UnknownProfile_AnswersNotFound()
    {
        var result = await new ApplyProfileHandler(_profiles, Service()).HandleAsync(new Contract.ProfilesApplyRequest(Id.New<Profile>()), CancellationToken.None);

        await Assert.That(result).IsTypeOf<Contract.ProfilesApplyResponse.NotFound>();
    }
}
