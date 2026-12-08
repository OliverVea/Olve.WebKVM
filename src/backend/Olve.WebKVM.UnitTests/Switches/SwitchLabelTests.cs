using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public sealed class SwitchLabelTests : IDisposable
{
    private readonly EntityStore<KvmSwitch> _switches = new([]);
    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly FakeTimeProvider _time = new();
    private readonly SwitchRequestQueue _queue;
    private readonly SwitchCatalog _catalog;
    private readonly SwitchService _service;

    public SwitchLabelTests()
    {
        _queue = new SwitchRequestQueue(new EntityStore<SwitchRequest>([]), _switches, new FakeKvmDriver(), new SwitchObservations(_observations), _time);
        _catalog = new SwitchCatalog(_switches, _queue);
        _service = new SwitchService(_switches, _observations, TestDevices.Views(new EntityStore<Device>([])), new SignalChecks(_observations, new EntityStore<Machine>([])));
    }

    public void Dispose() => _queue.Dispose();

    private static Contract.InputLabel[] Labels(params (int Input, string Label)[] labels) =>
        [.. labels.Select(l => new Contract.InputLabel { Input = l.Input, Label = l.Label })];

    private async Task<Contract.SwitchesCreateResponse> Create(Contract.InputLabel[]? labels, int inputCount = 4) =>
        await new CreateSwitchHandler(_catalog, _service, new SwitchCreateReplays(_time)).HandleAsync(
            new Contract.SwitchesCreateRequest(null, new Contract.NewSwitch
            {
                Key = "desk-kvm",
                Name = "Desk KVM",
                InputCount = inputCount,
                Connection = new() { Address = "http://192.0.2.10" },
                ReadsState = true,
                Labels = labels,
            }),
            CancellationToken.None);

    private Task<Contract.SwitchesUpdateResponse> Update(Id<KvmSwitch> id, Contract.InputLabel[]? labels, int inputCount = 4) =>
        new UpdateSwitchHandler(_catalog, _service).HandleAsync(
            new Contract.SwitchesUpdateRequest(id, new Contract.SwitchSettings
            {
                Key = "desk-kvm",
                Name = "Desk KVM",
                InputCount = inputCount,
                ReadsState = true,
                Labels = labels,
            }),
            CancellationToken.None);

    private static IReadOnlyList<string> LabelsOf(Contract.KvmSwitch body) => [.. body.Inputs.Select(i => $"{i.Input} {i.Label}")];

    [Test]
    public async Task Create_EachInputHasItsLabel_OrNone_AndAnUnknownSource()
    {
        var created = ((Contract.SwitchesCreateResponse.Created)await Create(Labels((2, "Laptop"), (1, "Workstation")))).Body;

        await Assert.That(LabelsOf(created)).IsEquivalentTo(["1 Workstation", "2 Laptop", "3 ", "4 "], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(created.Inputs.Select(i => i.Source).Distinct()).IsEquivalentTo([Contract.InputSource.Unknown]);
        await Assert.That(created.Output).IsEqualTo(Contract.OutputSink.Unknown);
    }

    [Test]
    public async Task Create_ALabelForAnInputItDoesntHave_TwoForOneInput_OrTooLong_Is400()
    {
        await Assert.That(await Create(Labels((5, "Five")))).IsTypeOf<Contract.SwitchesCreateResponse.BadRequest>();
        await Assert.That(await Create(Labels((1, "A"), (1, "B")))).IsTypeOf<Contract.SwitchesCreateResponse.BadRequest>();
        await Assert.That(await Create(Labels((1, new string('x', 41))))).IsTypeOf<Contract.SwitchesCreateResponse.BadRequest>();
        await Assert.That(_switches.List().Count).IsEqualTo(0);
    }

    [Test]
    public async Task Update_WithoutLabels_KeepsThose_OfTheInputsItStillHas()
    {
        var created = ((Contract.SwitchesCreateResponse.Created)await Create(Labels((1, "Workstation"), (4, "NAS")))).Body;

        var kept = ((Contract.SwitchesUpdateResponse.Ok)await Update(created.Id, null)).Body;
        var fewer = ((Contract.SwitchesUpdateResponse.Ok)await Update(created.Id, null, inputCount: 2)).Body;

        await Assert.That(LabelsOf(kept)).IsEquivalentTo(["1 Workstation", "2 ", "3 ", "4 NAS"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(LabelsOf(fewer)).IsEquivalentTo(["1 Workstation", "2 "], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Update_WithLabels_ReplacesThem_AndAnEmptyListClearsThem()
    {
        var created = ((Contract.SwitchesCreateResponse.Created)await Create(Labels((1, "Workstation")))).Body;

        var replaced = ((Contract.SwitchesUpdateResponse.Ok)await Update(created.Id, Labels((3, "Mini PC")))).Body;
        var cleared = ((Contract.SwitchesUpdateResponse.Ok)await Update(created.Id, [])).Body;

        await Assert.That(replaced.Inputs.Where(i => i.Label is not null).Select(i => $"{i.Input} {i.Label}")).IsEquivalentTo(["3 Mini PC"]);
        await Assert.That(cleared.Inputs.All(i => i.Label is null)).IsTrue();
    }

    [Test]
    public async Task Read_ShowsTheSourcesAndOutput_WhileConnected()
    {
        var created = ((Contract.SwitchesCreateResponse.Created)await Create(null)).Body;
        var signals = SwitchSignals.Unknown.WithSource(1, InputSource.Receiving).WithSource(4, InputSource.None) with { Output = OutputSink.Transmitting };
        _observations.Set(new SwitchObservation(created.Id, true, new KvmState(KvmPower.On, 1)) { Signals = signals });

        var read = ((Contract.SwitchesGetResponse.Ok)await new GetSwitchHandler(_switches, _service)
            .HandleAsync(new Contract.SwitchesGetRequest(created.Id), CancellationToken.None)).Body;

        await Assert.That(read.Inputs.Select(i => i.Source)).IsEquivalentTo(
            [Contract.InputSource.Receiving, Contract.InputSource.Unknown, Contract.InputSource.Unknown, Contract.InputSource.None],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(read.Output).IsEqualTo(Contract.OutputSink.Transmitting);
    }
}
