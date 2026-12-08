using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Presets;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.UnitTests.Machines;

public sealed class MachineHandlerTests : IDisposable
{
    private static readonly KvmSwitch Desk = TestSwitches.Kvm("desk-kvm");
    private static readonly KvmSwitch Usb = TestSwitches.Kvm("usb-switch");

    private readonly EntityStore<KvmSwitch> _switches = new([Desk, Usb]);
    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly EntityStore<SwitchRequest> _requests = new([]);
    private readonly FakeTimeProvider _time = new();
    private readonly SwitchRequestQueue _queue;
    private readonly SwitchRequestBatch _batch;
    private readonly TargetSetCatalog<Machine> _machines;
    private readonly TargetSetCatalog<Preset> _presets;
    private readonly MachineCreateReplays _replays;

    public MachineHandlerTests()
    {
        _queue = new SwitchRequestQueue(_requests, _switches, new FakeKvmDriver(), new SwitchObservations(_observations), _time);
        _batch = new SwitchRequestBatch(
            _switches,
            new SwitchService(_switches, _observations, TestDevices.Views(new([])), new SignalChecks(_observations, new EntityStore<Machine>([]))),
            new SwitchRequestChecks(new SwitchReconnects(), _time),
            _queue);
        _machines = new(new EntityStore<Machine>([]), _switches, "machine");
        _presets = new(new EntityStore<Preset>([]), _switches, "preset");
        _replays = new(_time);
    }

    private SignalChecks Checks => new(_observations, new EntityStore<Machine>([]));

    public void Dispose() => _queue.Dispose();

    private static Contract.MachineSettings Settings(string name, params (KvmSwitch Switch, int Input)[] inputs) => new()
    {
        Name = name,
        Inputs = [.. inputs.Select(i => new Contract.SwitchTarget { SwitchId = i.Switch.Id, Input = i.Input })],
    };

    private Task<Contract.MachinesCreateResponse> Create(Contract.MachineSettings settings, string? idempotencyKey = null) =>
        new CreateMachineHandler(_machines, _replays, Checks).HandleAsync(new Contract.MachinesCreateRequest(idempotencyKey, settings), CancellationToken.None);

    private async Task<Contract.Machine> Created(Contract.MachineSettings settings) =>
        ((Contract.MachinesCreateResponse.Created)await Create(settings)).Body;

    private Task<Contract.MachinesRequestResponse> SwitchAllHere(Id<Machine> id) =>
        new RequestMachineHandler(_machines, _batch).HandleAsync(new Contract.MachinesRequestRequest(id), CancellationToken.None);

    private void On(KvmSwitch kvmSwitch) => _observations.Set(new SwitchObservation(kvmSwitch.Id, true, new KvmState(KvmPower.On, 1)));

    [Test]
    public async Task Create_AnswersTheMachineAndItsLocation()
    {
        var created = (Contract.MachinesCreateResponse.Created)await Create(Settings("Laptop", (Desk, 2), (Usb, 2)));

        await Assert.That(created.Location).IsEqualTo($"/api/machines/{created.Body.Id.Value.Value}");
        await Assert.That(created.Body.Inputs.Select(i => (i.SwitchId, i.Input))).IsEquivalentTo([(Desk.Id, 2), (Usb.Id, 2)]);
    }

    [Test]
    public async Task Create_ATakenName_Is409_AnUnknownSwitch404_ABadInput400()
    {
        _ = await Created(Settings("Laptop", (Desk, 2)));

        await Assert.That(await Create(Settings("laptop", (Desk, 3)))).IsTypeOf<Contract.MachinesCreateResponse.Conflict>();
        await Assert.That(await Create(Settings("Other", (TestSwitches.Kvm("gone"), 1)))).IsTypeOf<Contract.MachinesCreateResponse.NotFound>();
        await Assert.That(await Create(Settings("Other", (Desk, 9)))).IsTypeOf<Contract.MachinesCreateResponse.BadRequest>();
    }

    [Test]
    public async Task Create_ARetryWithTheKey_AnswersTheFirstAnswer()
    {
        var first = await Create(Settings("Laptop", (Desk, 2)), "key-1");
        var again = await Create(Settings("Something else", (Usb, 1)), "key-1");

        await Assert.That(again).IsSameReferenceAs(first);
        await Assert.That(_machines.List().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Update_ReplacesIt_And404sAnUnknownOne()
    {
        var laptop = await Created(Settings("Laptop", (Desk, 2)));

        var updated = await new UpdateMachineHandler(_machines, Checks).HandleAsync(
            new Contract.MachinesUpdateRequest(laptop.Id, Settings("Laptop", (Usb, 2))),
            CancellationToken.None);
        var unknown = await new UpdateMachineHandler(_machines, Checks).HandleAsync(
            new Contract.MachinesUpdateRequest(Id.New<Machine>(), Settings("Other", (Usb, 2))),
            CancellationToken.None);

        await Assert.That(((Contract.MachinesUpdateResponse.Ok)updated).Body.Inputs.Single().SwitchId).IsEqualTo(Usb.Id);
        await Assert.That(unknown).IsTypeOf<Contract.MachinesUpdateResponse.NotFound>();
    }

    [Test]
    public async Task Delete_RemovesIt_ARepeatIs404()
    {
        var laptop = await Created(Settings("Laptop", (Desk, 2)));
        var handler = new DeleteMachineHandler(_machines);

        await Assert.That(await handler.HandleAsync(new(laptop.Id), CancellationToken.None)).IsTypeOf<Contract.MachinesDeleteResponse.NoContent>();
        await Assert.That(await handler.HandleAsync(new(laptop.Id), CancellationToken.None)).IsTypeOf<Contract.MachinesDeleteResponse.NotFound>();
    }

    [Test]
    public async Task SwitchAllHere_AcceptsARequestPerSwitch()
    {
        var laptop = await Created(Settings("Laptop", (Desk, 2), (Usb, 3)));
        On(Desk);
        On(Usb);

        var accepted = (Contract.MachinesRequestResponse.Accepted)await SwitchAllHere(laptop.Id);

        await Assert.That(accepted.Body.Requests.Select(r => (r.SwitchId, r.Input))).IsEquivalentTo([(Desk.Id, 2), (Usb.Id, 3)]);
        await Assert.That(accepted.Body.Requests.Select(r => r.RequestId)).IsEquivalentTo(_requests.List().Select(r => r.Id));
    }

    [Test]
    public async Task SwitchAllHere_OneSwitchUnavailable_AsksNone()
    {
        var laptop = await Created(Settings("Laptop", (Desk, 2), (Usb, 3)));
        On(Desk);

        var unavailable = (Contract.MachinesRequestResponse.ServiceUnavailable)await SwitchAllHere(laptop.Id);

        await Assert.That(unavailable.Body.Single().Tags).IsEquivalentTo(["xiao-unreachable"]);
        await Assert.That(_requests.List().Count).IsEqualTo(0);
        await Assert.That(await SwitchAllHere(Id.New<Machine>())).IsTypeOf<Contract.MachinesRequestResponse.NotFound>();
    }

    [Test]
    public async Task ApplyPreset_WithNoSwitchLeft_Is400()
    {
        var created = (Contract.PresetsCreateResponse.Created)await new CreatePresetHandler(_presets, new PresetCreateReplays(_time)).HandleAsync(
            new Contract.PresetsCreateRequest(null, new Contract.PresetSettings { Name = "Work", Inputs = [new() { SwitchId = Usb.Id, Input = 1 }] }),
            CancellationToken.None);
        _presets.Drop(t => t.SwitchId == Usb.Id);

        var applied = await new RequestPresetHandler(_presets, _batch).HandleAsync(new(created.Body.Id), CancellationToken.None);

        await Assert.That(applied).IsTypeOf<Contract.PresetsRequestResponse.BadRequest>();
    }
}
