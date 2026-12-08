using Microsoft.Extensions.Time.Testing;
using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Requests;

public sealed class SwitchRequestBatchTests : IDisposable
{
    private static readonly KvmSwitch Desk = TestSwitches.Kvm("desk-kvm");
    private static readonly KvmSwitch Usb = TestSwitches.Kvm("usb-switch");

    private readonly EntityStore<KvmSwitch> _switches = new([Desk, Usb]);
    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly EntityStore<SwitchRequest> _requests = new([]);
    private readonly FakeTimeProvider _time = new();
    private readonly SwitchReconnects _reconnects = new();
    private readonly SwitchRequestQueue _queue;
    private readonly SwitchRequestBatch _batch;

    public SwitchRequestBatchTests()
    {
        _queue = new SwitchRequestQueue(_requests, _switches, new FakeKvmDriver(), new SwitchObservations(_observations), _time);
        _batch = new SwitchRequestBatch(
            _switches,
            new SwitchService(_switches, _observations, TestDevices.Views(new([])), new SignalChecks(_observations, new EntityStore<Machine>([]))),
            new SwitchRequestChecks(_reconnects, _time),
            _queue);
    }

    public void Dispose() => _queue.Dispose();

    private void Observe(KvmSwitch kvmSwitch, KvmPower power) =>
        _observations.Set(new SwitchObservation(kvmSwitch.Id, true, new KvmState(power, power == KvmPower.On ? 1 : null)));

    private SwitchBatchOutcome Request(params SwitchTarget[] targets) => _batch.Request(targets, new ResultProblem("Nothing to ask."));

    [Test]
    public async Task EveryoneOn_AcceptsOneRequestPerSwitch()
    {
        Observe(Desk, KvmPower.On);
        Observe(Usb, KvmPower.On);

        var outcome = Request(new SwitchTarget(Desk.Id, 2), new SwitchTarget(Usb.Id, 3));

        var accepted = (SwitchBatchOutcome.Accepted)outcome;
        await Assert.That(accepted.Requests.Select(r => (r.SwitchId, r.Input))).IsEquivalentTo([(Desk.Id, 2), (Usb.Id, 3)]);
    }

    [Test]
    public async Task OneOff_AsksNone_WithItsProblem_AndNoRetryAfter()
    {
        Observe(Desk, KvmPower.On);
        Observe(Usb, KvmPower.Off);

        var unavailable = (SwitchBatchOutcome.Unavailable)Request(new SwitchTarget(Desk.Id, 2), new SwitchTarget(Usb.Id, 3));

        await Assert.That(unavailable.Problems.Single().Tags).IsEquivalentTo(["kvm-off"]);
        await Assert.That(unavailable.RetryAfter).IsNull();
        await Assert.That(_requests.List().Count).IsEqualTo(0);
    }

    [Test]
    public async Task BothStarting_RetryAfterIsTheirWait_ButOneWaitUnknownLeavesItOut()
    {
        Observe(Desk, KvmPower.Starting);
        Observe(Usb, KvmPower.Starting);

        var starting = (SwitchBatchOutcome.Unavailable)Request(new SwitchTarget(Desk.Id, 2), new SwitchTarget(Usb.Id, 3));
        _observations.Set(SwitchObservation.Unavailable(Usb.Id));
        var notAnswering = (SwitchBatchOutcome.Unavailable)Request(new SwitchTarget(Desk.Id, 2), new SwitchTarget(Usb.Id, 3));

        await Assert.That(starting.Problems.Count).IsEqualTo(2);
        await Assert.That(starting.RetryAfter).IsEqualTo(SwitchRequestChecks.StartingRetryAfterSeconds);
        await Assert.That(notAnswering.Problems.Select(p => p.Tags.Single())).IsEquivalentTo(["kvm-starting", "xiao-unreachable"]);
        await Assert.That(notAnswering.RetryAfter).IsNull();
    }

    [Test]
    public async Task NothingToAsk_OrAnInputTheSwitchDoesntHave_IsInvalid()
    {
        Observe(Desk, KvmPower.On);

        await Assert.That(Request()).IsTypeOf<SwitchBatchOutcome.Invalid>();
        await Assert.That(Request(new SwitchTarget(Desk.Id, 5))).IsTypeOf<SwitchBatchOutcome.Invalid>();
        await Assert.That(_requests.List().Count).IsEqualTo(0);
    }
}
