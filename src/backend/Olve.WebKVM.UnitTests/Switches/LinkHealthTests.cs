using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

// Retries that never succeed, from test-kvm's log of 2026-12-09. test-kvm-asleep.log: input 1 (Port3) while fortress's
// display slept (09:01:20), its wake and lock (09:01:44), a single toggle after it and the relock. test-kvm-output-fail.log:
// the output's FRL2 failing to train to the monitor every ~0.6 s from 09:29:55. test-kvm-retrain.log: a normal retrain
// at 09:28:29, one FRL2 Fail before FRL2 Success.
public sealed class LinkHealthTests
{
    private static string[] Fixture(string name) => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Switches", "Fixtures", name));

    private static IEnumerable<(string Line, SwitchSignals Signals)> Replay(IEnumerable<string> lines, SwitchSignals? from = null)
    {
        var signals = from ?? SwitchSignals.Unknown;
        foreach (var line in lines)
        {
            signals = SignalParser.Apply(signals, line, 1);
            yield return (line, signals);
        }
    }

    private static SwitchSignals Last(IEnumerable<string> lines, SwitchSignals? from = null) => Replay(lines, from).Last().Signals;

    private static readonly SwitchSignals Transmitting = Last(
        ["Port3:RxReceiving", "Port4:PlugTxStable", "Port4:FRL2 Success"]);

    [Test]
    public async Task Asleep_ThreeTogglesWithoutALock_ShowNoVideo()
    {
        var replay = Replay(Fixture("test-kvm-asleep.log")).ToList();
        var toggles = replay.Select((r, i) => (r, i)).Where(x => x.r.Line == "Port3:RxHpd Toggled").Select(x => x.i).ToList();

        await Assert.That(replay[toggles[1]].Signals.Input1).IsNotEqualTo(InputSource.NoVideo);
        await Assert.That(replay[toggles[2]].Signals.Input1).IsEqualTo(InputSource.NoVideo);
    }

    [Test]
    public async Task Asleep_TheRetrysOwnLines_KeepNoVideo_UntilTheLock()
    {
        var replay = Replay(Fixture("test-kvm-asleep.log")).ToList();
        var third = replay.FindIndex(r => r.Signals.Input1 == InputSource.NoVideo);
        var locked = replay.FindIndex(r => r.Line == "Port3:PlugRxInputLock");

        await Assert.That(replay[third..locked].Select(r => r.Signals.Input1).Distinct()).IsEquivalentTo([InputSource.NoVideo]);
        await Assert.That(replay[locked].Signals.Input1).IsEqualTo(InputSource.Receiving);
    }

    [Test]
    public async Task Waking_ASingleToggleAfterTheLock_IsNotNoVideo()
    {
        var replay = Replay(Fixture("test-kvm-asleep.log")).ToList();
        var locked = replay.FindIndex(r => r.Line == "Port3:PlugRxInputLock");

        await Assert.That(replay[locked..].Any(r => r.Signals.Input1 == InputSource.NoVideo)).IsFalse();
        await Assert.That(replay[^1].Signals.Input1).IsEqualTo(InputSource.Receiving);
    }

    [Test]
    public async Task Fallback_TwoTogglesSplitByRoutingChanges_IsNotNoVideo()
    {
        var replay = Replay(Fixture("fortress-fallback.log")).ToList();

        await Assert.That(replay.Any(r => r.Signals.Input1 == InputSource.NoVideo)).IsFalse();
    }

    [Test]
    public async Task NoVideo_EndsOnPlugRxReset()
    {
        var asleep = Last(Fixture("test-kvm-asleep.log").TakeWhile(l => l != "Port3:PlugRxInputLock"));

        await Assert.That(asleep.Input1).IsEqualTo(InputSource.NoVideo);
        await Assert.That(SignalParser.Apply(asleep, "Port3:PlugRxReset").Input1).IsEqualTo(InputSource.None);
    }

    [Test]
    public async Task NoVideo_OnTheActiveInput_LeavesTheSignalUnsettled()
    {
        var asleep = Last(Fixture("test-kvm-asleep.log").TakeWhile(l => l != "Port3:PlugRxInputLock"), Transmitting);

        await Assert.That(asleep.SettledSignalOf(1)).IsNull();
    }

    [Test]
    public async Task OutputFail_ThreeFailsWithoutASuccess_ShowFailing()
    {
        var replay = Replay(Fixture("test-kvm-output-fail.log")).ToList();
        var fails = replay.Select((r, i) => (r, i)).Where(x => x.r.Line == "Port4:FRL2 Fail").Select(x => x.i).ToList();

        await Assert.That(fails.Count).IsGreaterThanOrEqualTo(SignalParser.Repeats);
        await Assert.That(replay[fails[1]].Signals.Output).IsNotEqualTo(OutputSink.Failing);
        await Assert.That(replay[fails[2]].Signals.Output).IsEqualTo(OutputSink.Failing);
    }

    [Test]
    public async Task OutputFail_TheRetrysOwnLines_KeepFailing()
    {
        var replay = Replay(Fixture("test-kvm-output-fail.log")).ToList();
        var failing = replay.FindIndex(r => r.Signals.Output == OutputSink.Failing);

        await Assert.That(replay[failing..].Select(r => r.Signals.Output).Distinct()).IsEquivalentTo([OutputSink.Failing]);
        await Assert.That(replay[^1].Signals.Settled).IsFalse();
    }

    [Test]
    public async Task OutputFail_EndsOnTheNextSuccess()
    {
        var failing = Last(Fixture("test-kvm-output-fail.log"));

        var trained = Last(["Port4:PlugTxStable", "Port4:FRL2 Success"], failing);

        await Assert.That(trained.Output).IsEqualTo(OutputSink.Transmitting);
        await Assert.That(trained.OutputFails).IsEqualTo(0);
    }

    [Test]
    public async Task OutputFail_KeepsFailingThroughARoutingChange_AndEndsOnPlugTxReset()
    {
        var failing = Last(Fixture("test-kvm-output-fail.log"));

        await Assert.That(SignalParser.Apply(failing, "Routing Change Port2=>TxA").Output).IsEqualTo(OutputSink.Failing);
        await Assert.That(SignalParser.Apply(failing, "Port4:PlugTxReset").Output).IsEqualTo(OutputSink.None);
    }

    [Test]
    public async Task ANormalRetrain_OneFailThenSuccess_IsNotFailing()
    {
        var replay = Replay(Fixture("test-kvm-retrain.log")).ToList();

        await Assert.That(replay.Count(r => r.Line == "Port4:FRL2 Fail")).IsEqualTo(1);
        await Assert.That(replay.Any(r => r.Signals.Output == OutputSink.Failing)).IsFalse();
        await Assert.That(replay[^1].Signals.Output).IsEqualTo(OutputSink.Transmitting);
    }

    [Test]
    public async Task FailureRestart_IsNotCountedAsAFail()
    {
        var signals = Last(["Port4:FRL2 failure restart", "Port4:FRL2 failure restart", "Port4:FRL2 failure restart"], Transmitting);

        await Assert.That(signals.OutputFails).IsEqualTo(0);
    }
}
