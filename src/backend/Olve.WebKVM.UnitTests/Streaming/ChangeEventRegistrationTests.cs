using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Presets;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Streaming;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Streaming;

public sealed class ChangeEventRegistrationTests : IDisposable
{
    private static readonly KvmSwitch Kvm = TestSwitches.Kvm();

    private readonly EntityStore<KvmSwitch> _switches = new([Kvm]);

    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly EntityStore<SwitchRequest> _requests = new([]);
    private readonly EntityStore<Device> _devices = new([]);
    private readonly EntityStore<DeviceSetup> _setups = new([]);
    private readonly EntityStore<Machine> _machines = new([]);
    private readonly EntityStore<Preset> _presets = new([]);
    private readonly ChangeBroadcaster _broadcaster = new(new FakeTimeProvider(), NullLogger<ChangeBroadcaster>.Instance);
    private readonly SwitchLogs _logs;
    private readonly ChangeSubscription _subscription;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeKvmDriver _driver = new();
    private readonly CancellationTokenSource _stop = new();

    public ChangeEventRegistrationTests()
    {
        var checks = new SignalChecks(_observations, _machines);
        var readings = new SwitchService(_switches, _observations, TestDevices.Views(_devices), checks);
        _logs = new SwitchLogs(_broadcaster, _time);
        _ = new ChangeEventRegistration(_switches, _observations, _requests, _devices, _setups, readings, _broadcaster, _machines, _presets, _logs, checks)
            .OnStartupAsync(CancellationToken.None);
        _subscription = _broadcaster.Subscribe(null);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _subscription.Dispose();
    }

    // A queue whose presses are confirmed as in the service: a SwitchMonitor follows the fake driver, and its
    // current state is observed before this returns.
    private async Task<SwitchRequestQueue> FollowedQueueAsync()
    {
        var observations = new SwitchObservations(_observations);
        _ = TestSwitches.Monitor(_switches, observations, _driver, new SwitchReconnects(), _time)
            .FollowAsync(Kvm, _stop.Token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await observations.WaitUntilAsync(Kvm.Id, state => state is not null, timeout.Token);
        return new SwitchRequestQueue(_requests, _switches, _driver, observations, _time);
    }

    private static string Describe(Contract.KvmEvent payload) => payload switch
    {
        Contract.SwitchRequestEvent request => $"switch-request {request.Status}",
        Contract.SwitchStateEvent state => $"switch.state {state.State} {state.ActiveInput}",
        _ => payload.GetType().Name,
    };

    private List<Contract.KvmEvent> Drain()
    {
        var items = new List<Contract.KvmEvent>();
        while (_subscription.Reader.TryRead(out var item))
        {
            items.Add(item.Data);
        }

        return items;
    }

    private static string Json(Contract.KvmEvent payload) => JsonSerializer.Serialize(payload, Contract.ServiceJsonContext.Default.KvmEvent);

    [Test]
    public async Task Observation_PublishesTheFullSwitch_AsGetAnswersIt()
    {
        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.On, 2)));
        _observations.Set(new SwitchObservation(Kvm.Id, true, null));
        _observations.Set(SwitchObservation.Unavailable(Kvm.Id));

        var events = Drain().Cast<Contract.SwitchStateEvent>().ToList();

        await Assert.That(events.Count).IsEqualTo(3);
        await Assert.That(events[0].Id).IsEqualTo(Kvm.Id);
        await Assert.That(events[0].Name).IsEqualTo("HDMI KVM 1");
        await Assert.That(events[0].InputCount).IsEqualTo(4);
        await Assert.That(((Contract.EspHomeConnection)events[0].Connection).Address).IsEqualTo("http://kvm-1.invalid");
        await Assert.That(events[0].ReadsState).IsTrue();
        await Assert.That(events[0].State).IsEqualTo(Contract.SwitchState.On);
        await Assert.That(events[0].ActiveInput).IsEqualTo(2);
        await Assert.That(events[1].State).IsEqualTo(Contract.SwitchState.Unknown);
        await Assert.That(events[1].ActiveInput).IsNull();
        await Assert.That(events[2].State).IsEqualTo(Contract.SwitchState.Unavailable);
        await Assert.That(Json(events[0])).StartsWith($$"""{"type":"switch.state","id":"{{Kvm.Id.Value.Value}}","key":"kvm-1",""");
    }

    [Test]
    public async Task SwitchAdded_PublishesItUnavailable()
    {
        var added = TestSwitches.Kvm("kvm-2");

        _switches.Set(added);

        var published = (Contract.SwitchStateEvent)Drain().Single();
        await Assert.That(published.Id).IsEqualTo(added.Id);
        await Assert.That(published.Key).IsEqualTo("kvm-2");
        await Assert.That(published.State).IsEqualTo(Contract.SwitchState.Unavailable);
    }

    [Test]
    public async Task SwitchChanged_KeepsWhatWasObserved_UntilItsAddressChanges()
    {
        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.On, 2)));
        Drain();

        _switches.Set(Kvm with { Name = "Renamed" });
        _switches.Set(Kvm with { Name = "Renamed", Connection = new EspHomeConnection(new Uri("http://kvm-1b.invalid")) });

        await Assert.That(Drain().Cast<Contract.SwitchStateEvent>().Select(e => $"{e.Name} {((Contract.EspHomeConnection)e.Connection).Address} {e.State} {e.ActiveInput}")).IsEquivalentTo(
            ["Renamed http://kvm-1.invalid On 2", "Renamed http://kvm-1b.invalid Unavailable "],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task SwitchRemoved_FailsItsRequests_ThenPublishesSwitchRemoved()
    {
        using var queue = await FollowedQueueAsync();
        _driver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = queue.Accept(Kvm, 3);
        await _driver.PressStarted.Task;
        Drain();

        _ = new SwitchCatalog(_switches, queue).Remove(Kvm.Id);
        _driver.Gate.SetResult();
        await queue.IdleAsync(Kvm.Id);

        var events = Drain();
        await Assert.That(events.Select(Describe)).IsEquivalentTo(
            ["switch-request Failed", nameof(Contract.SwitchRemovedEvent)],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Json(events[1])).IsEqualTo($$"""{"type":"switch.removed","id":"{{Kvm.Id.Value.Value}}","key":"kvm-1"}""");
    }

    [Test]
    public async Task UnchangedObservation_PublishesNothing()
    {
        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.On, 2)));
        Drain();

        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.On, 2)));

        await Assert.That(Drain()).IsEmpty();
    }

    [Test]
    public async Task Request_Pressed_PublishesEachStatus_WithTheNewStateBeforeDone()
    {
        using var queue = await FollowedQueueAsync();
        Drain();

        var accepted = queue.Accept(Kvm, 3);
        await queue.IdleAsync(Kvm.Id);

        var events = Drain();
        await Assert.That(events.Select(Describe)).IsEquivalentTo(
            ["switch-request Pending", "switch-request Pressing", "switch.state On 3", "switch-request Done"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var requests = events.OfType<Contract.SwitchRequestEvent>().ToList();
        await Assert.That(requests.All(e => e.RequestId == accepted.Id && e.SwitchId == Kvm.Id && e.Input == 3)).IsTrue();
        await Assert.That(Json(requests[0])).StartsWith($$"""{"type":"switch-request","requestId":"{{accepted.Id.Value.Value}}",""");
    }

    [Test]
    public async Task Request_AlreadyOnThatInput_PublishesPendingThenDone_AndPressesNothing()
    {
        using var queue = await FollowedQueueAsync();
        Drain();

        _ = queue.Accept(Kvm, 1);
        await queue.IdleAsync(Kvm.Id);

        await Assert.That(Drain().Select(Describe)).IsEquivalentTo(
            ["switch-request Pending", "switch-request Done"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(_driver.Presses).IsEmpty();
    }

    [Test]
    public async Task Request_PastItsRetention_IsDeletedWithoutAnEvent()
    {
        using var queue = await FollowedQueueAsync();
        var accepted = queue.Accept(Kvm, 3);
        await queue.IdleAsync(Kvm.Id);
        Drain();

        _time.Advance(SwitchRequestQueue.Retention + TimeSpan.FromSeconds(1));

        await Assert.That(queue.Find(accepted.Id)).IsNull();
        await Assert.That(Drain()).IsEmpty();
    }

    [Test]
    public async Task MachineChanges_PublishMachineEvents()
    {
        var machine = new Machine(Id.New<Machine>(), "Laptop", [new SwitchTarget(Kvm.Id, 2)]);

        _machines.Set(machine);
        _machines.Set(machine with { Name = "Laptop 2" });
        _ = _machines.Delete(machine.Id);

        var events = Drain();
        await Assert.That(events.Select(e => e.GetType().Name)).IsEquivalentTo(
            ["MachineChangedEvent", "MachineChangedEvent", "MachineRemovedEvent"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(((Contract.MachineChangedEvent)events[1]).Inputs.Single().Input).IsEqualTo(2);
        await Assert.That(Json(events[1])).StartsWith("""{"type":"machine.changed",""");
        await Assert.That(Json(events[2])).StartsWith("""{"type":"machine.removed",""");
    }

    [Test]
    public async Task PresetChanges_PublishPresetEvents()
    {
        var preset = new Preset(Id.New<Preset>(), "Work", [new SwitchTarget(Kvm.Id, 1)]);

        _presets.Set(preset);
        _ = _presets.Delete(preset.Id);

        var events = Drain();
        await Assert.That(Json(events[0])).StartsWith("""{"type":"preset.changed",""");
        await Assert.That(((Contract.PresetRemovedEvent)events[1]).Name).IsEqualTo("Work");
    }

    [Test]
    public async Task LogLine_PublishesSwitchLog_AndTheSwitchShowsWhatItChanged()
    {
        var entry = _logs.Append(Kvm.Id, new KvmLogLine(KvmLogSource.Serial, "Port3:RxReceiving") { Boot = "0e3e", Sequence = 1 })!;
        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.On, 1))
        {
            Signals = SwitchSignals.Unknown.WithSource(1, InputSource.Receiving),
        });

        var events = Drain();
        var log = (Contract.SwitchLogEvent)events[0];
        await Assert.That(log.SwitchId).IsEqualTo(Kvm.Id);
        await Assert.That(log.Lines.Single().Id).IsEqualTo(entry.Id);
        await Assert.That(log.Lines.Single().Source).IsEqualTo(Contract.SwitchLogSource.Serial);
        await Assert.That(Json(events[0])).StartsWith("""{"type":"switch.log",""");
        await Assert.That(((Contract.SwitchStateEvent)events[1]).Inputs[0].Source).IsEqualTo(Contract.InputSource.Receiving);
    }
}
