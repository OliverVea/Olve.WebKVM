using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Presets;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Streaming;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Streaming;

// A switch's signal check as events: switch.state, then machine.changed, then signal.degraded, each only on a change.
public sealed class SignalEventTests : IDisposable
{
    private static readonly KvmSwitch Kvm = TestSwitches.Kvm();

    private static readonly SwitchSignals Frl444 = Read(
        "Port3:Rx FRL 0->2, set 1", "Port3:DSC detected, 7", "Port3:RxReceiving", "Port4:Get Vic = [76]", "Port4:Y1Y0 = 2,2",
        "Port4:Tx Pixel Frequency = 593, 24bit, Lane = 600", "Port4:PlugTxStable", "Port4:FRL2 Success");

    private static readonly SwitchSignals Tmds420 = Read(
        "Port3:Rx FRL 2->0, set 1", "Port3:RxReceiving", "Port4:Get Vic = [76]", "Port4:Y1Y0 = 3,2",
        "Port4:Tx Pixel Frequency = 593, 24bit, Lane = 593", "Port4:Normal TMDS setup", "Port4:PlugTxStable");

    private readonly EntityStore<KvmSwitch> _switches = new([Kvm]);
    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly EntityStore<Machine> _machines = new([]);
    private readonly ChangeBroadcaster _broadcaster = new(new FakeTimeProvider(), NullLogger<ChangeBroadcaster>.Instance);
    private readonly ChangeSubscription _subscription;
    private readonly Machine _fortress;

    public SignalEventTests()
    {
        var time = new FakeTimeProvider();
        var devices = new EntityStore<Device>([]);
        var checks = new SignalChecks(_observations, _machines);
        _ = new ChangeEventRegistration(
                _switches,
                _observations,
                new EntityStore<SwitchRequest>([]),
                devices,
                new EntityStore<DeviceSetup>([]),
                new SwitchService(_switches, _observations, TestDevices.Views(devices), checks),
                _broadcaster,
                _machines,
                new EntityStore<Preset>([]),
                new SwitchLogs(_broadcaster, time),
                checks)
            .OnStartupAsync(CancellationToken.None);
        _fortress = new Machine(Id.New<Machine>(), "fortress", [new SwitchTarget(Kvm.Id, 1)])
        {
            ExpectedSignals = [new MachineExpectedSignal(Kvm.Id, new ExpectedSignal(ColorFormat: ColorFormat.YCbCr444, Link: LinkMode.Frl, Dsc: true))],
        };
        _subscription = _broadcaster.Subscribe(null);
    }

    public void Dispose() => _subscription.Dispose();

    private static SwitchSignals Read(params string[] lines) => lines.Aggregate(SwitchSignals.Unknown, (s, l) => SignalParser.Apply(s, l, 1));

    private void Observe(SwitchSignals signals, int input = 1) =>
        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.On, input)) { Signals = signals });

    private List<Contract.KvmEvent> Drain()
    {
        var items = new List<Contract.KvmEvent>();
        while (_subscription.Reader.TryRead(out var item))
        {
            items.Add(item.Data);
        }

        return items;
    }

    private string Events() => string.Join(" | ", Drain().Select(Describe));

    private static string Describe(Contract.KvmEvent e) => e switch
    {
        Contract.SwitchStateEvent s => $"switch.state {s.SignalCheck?.Status.ToString() ?? "-"}",
        Contract.MachineChangedEvent m => $"machine.changed {string.Join(",", m.SignalChecks.Select(c => c.Status))}",
        Contract.SignalDegradedEvent d => $"signal.degraded {string.Join("; ", d.Mismatches.Select(x => x.Reason))}",
        Contract.OutputFailingEvent o => $"output.failing {o.Reason}",
        _ => e.GetType().Name,
    };

    [Test]
    public async Task ADegradedSignal_SendsTheSwitch_TheMachine_ThenSignalDegraded_Once()
    {
        _machines.Set(_fortress);
        Observe(Frl444);
        _ = Drain();

        Observe(Tmds420);
        var degraded = Drain().Select(Describe).ToList();
        Observe(Tmds420 with { Input2 = InputSource.Receiving });
        var again = Drain().Select(Describe).ToList();

        await Assert.That(string.Join(" | ", degraded)).IsEqualTo("switch.state Degraded | machine.changed Degraded | signal.degraded 4:2:0 instead of 4:4:4; TMDS instead of FRL; no DSC instead of DSC");
        await Assert.That(string.Join(" | ", again)).IsEqualTo("switch.state Degraded");
    }

    [Test]
    public async Task AFailingOutput_SendsTheSwitch_ThenOutputFailing_Once()
    {
        _machines.Set(_fortress);
        Observe(Frl444);
        _ = Drain();
        var failing = new[] { "Port4:FRL2 Fail", "Port4:FRL2 Fail", "Port4:FRL2 Fail" }.Aggregate(Frl444, (s, l) => SignalParser.Apply(s, l, 1));

        Observe(failing);
        var started = Events();
        Observe(failing with { Input2 = InputSource.Receiving });
        var again = Events();
        Observe(SignalParser.Apply(failing, "Port4:FRL2 Success", 1));
        var ended = Events();

        await Assert.That(started).IsEqualTo("switch.state Pending | machine.changed Pending | output.failing Can't reach the monitor");
        await Assert.That(again).IsEqualTo("switch.state Pending");
        await Assert.That(ended).IsEqualTo("switch.state Ok | machine.changed Ok");
    }

    [Test]
    public async Task BackToOk_SendsNoSignalDegraded()
    {
        _machines.Set(_fortress);
        Observe(Tmds420);
        _ = Drain();

        Observe(Frl444);

        await Assert.That(Events()).IsEqualTo("switch.state Ok | machine.changed Ok");
    }

    [Test]
    public async Task ExpectingASignal_RechecksTheSwitch()
    {
        _machines.Set(_fortress with { ExpectedSignals = [] });
        Observe(Tmds420);
        _ = Drain();

        _machines.Set(_fortress);

        await Assert.That(Events()).IsEqualTo("machine.changed Degraded | switch.state Degraded | signal.degraded 4:2:0 instead of 4:4:4; TMDS instead of FRL; no DSC instead of DSC");
    }

    [Test]
    public async Task AnotherInput_HasNoCheck()
    {
        _machines.Set(_fortress);
        Observe(Tmds420);
        _ = Drain();

        Observe(Tmds420, input: 2);

        await Assert.That(Events()).IsEqualTo("switch.state - | machine.changed ");
    }
}
