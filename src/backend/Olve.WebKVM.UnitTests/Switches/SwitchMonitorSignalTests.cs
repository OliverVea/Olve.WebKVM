using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

// The monitor keeps each switch's log and reads its inputs and output from the serial lines.
public sealed class SwitchMonitorSignalTests : IDisposable
{
    private static readonly KvmSwitch Kvm = TestSwitches.Kvm();

    private readonly EntityStore<KvmSwitch> _switches = new([Kvm]);
    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly Channel<SwitchObservation> _observed = Channel.CreateUnbounded<SwitchObservation>();
    private readonly FakeTimeProvider _time = new();
    private readonly FakeKvmDriver _driver = new();
    private readonly SwitchLogs _logs;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _following;

    public SwitchMonitorSignalTests()
    {
        _observations.OnAdded.Subscribe(e => _observed.Writer.TryWrite(e.Entity));
        _observations.OnUpdated.Subscribe(e => _observed.Writer.TryWrite(e.After));
        _logs = TestSwitches.Logs(_time);
        _following = TestSwitches.Monitor(_switches, new SwitchObservations(_observations), _driver, new SwitchReconnects(), _time, _logs)
            .FollowAsync(Kvm, _stop.Token);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _following.Wait(TimeSpan.FromSeconds(10));
        _timeout.Dispose();
        _stop.Dispose();
    }

    private ValueTask<SwitchObservation> Next() => _observed.Reader.ReadAsync(_timeout.Token);

    private void Send(DriverEvent driverEvent) => _driver.Events.Writer.TryWrite(driverEvent);

    private static KvmLogLine Serial(long sequence, string text) => new(KvmLogSource.Serial, text) { Boot = "0e3e", Sequence = sequence };

    private IReadOnlyList<string> Kept() => [.. _logs.Read(Kvm.Id, null).Lines.Select(l => l.Text)];

    [Test]
    public async Task SerialLine_IsKept_AndChangesTheSignals()
    {
        _ = await Next();

        Send(Serial(1, "Port3:RxReceiving"));

        var observed = await Next();
        await Assert.That(observed.Signals.Input1).IsEqualTo(InputSource.Receiving);
        await Assert.That(observed.State).IsEqualTo(new KvmState(KvmPower.On, 1));
        await Assert.That(Kept()).IsEquivalentTo(["Port3:RxReceiving"]);
    }

    [Test]
    public async Task ALineSentAgain_IsNeitherKeptNorRead()
    {
        _ = await Next();
        Send(Serial(1, "Port3:PlugRxDetect"));
        _ = await Next();

        Send(Serial(1, "Port3:PlugRxDetect"));
        Send(new KvmLogLine(KvmLogSource.Serial, "Port2:RxReceiving") { Boot = "0e3e", Sequence = 2, Replay = true });
        Send(new KvmLogLine(KvmLogSource.Xiao, "Port1:RxReceiving"));
        Send(Serial(3, "Port0:PlugRxDetect"));

        var observed = await Next();
        await Assert.That(observed.Signals).IsEqualTo(SwitchSignals.Unknown.WithSource(1, InputSource.Detected).WithSource(4, InputSource.Detected));
        await Assert.That(Kept()).IsEquivalentTo(["Port3:PlugRxDetect", "Port2:RxReceiving", "Port1:RxReceiving", "Port0:PlugRxDetect"]);
    }

    [Test]
    public async Task SwitchOff_TheSignalsAreUnknownAgain()
    {
        _ = await Next();
        Send(Serial(1, "Port4:PlugTxTransmitVideo"));
        await Assert.That((await Next()).Signals.Output).IsEqualTo(OutputSink.Transmitting);

        Send(new KvmStateChanged(new KvmState(KvmPower.Off, null)));

        await Assert.That((await Next()).Signals).IsEqualTo(SwitchSignals.Unknown);
    }
}
