using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

// The HDMI signal from the KC-KVM842's serial log, and the check against a machine's expected signal. The fixtures are
// prod's log of 2026-12-09 for fortress on input 1: fortress-fallback.log is the drop after a KVM timeout, from FRL with
// DSC at 4:4:4 to 4:2:0 over TMDS (Rx FRL 0->0, then an HPD toggle with no link line); fortress-replug.log starts at 4:2:0 over TMDS and ends after the cable
// was replugged, back on FRL 2 with DSC at 4:4:4.
public sealed class SignalVideoTests
{
    private static readonly ExpectedSignal Fortress = new(new Resolution(3840, 2160), 120, ColorFormat.YCbCr444, 24, LinkMode.Frl, 2, true);

    private static string[] Fixture(string name) => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Switches", "Fixtures", name));

    // Replays the lines as the monitor does, the active input following each routing change.
    private static IEnumerable<(SwitchSignals Signals, int Active)> Replay(IEnumerable<string> lines, int active = 1)
    {
        var signals = SwitchSignals.Unknown;
        foreach (var line in lines)
        {
            if (line.StartsWith("Routing Change Port", StringComparison.Ordinal))
            {
                active = 4 - (line["Routing Change Port".Length] - '0');
            }

            signals = SignalParser.Apply(signals, line, active);
            yield return (signals, active);
        }
    }

    private static (SwitchSignals Signals, int Active) Last(IEnumerable<string> lines) => Replay(lines).Last();

    [Test]
    public async Task FrlWithDsc_TheRealLines_Read444Frl2Dsc()
    {
        var (signals, _) = Last(
        [
            "Port3:PlugRxDetect",
            "Port3:Rx FRL 0->2, set 1",
            "Port3:DSC detected, 7",
            "Port3:RxReceiving",
            "Port3:Get Vic = [76]",
            "Port4:Get Vic = [76]",
            "Port4:Y1Y0 = 2,2",
            "Port4:Tx Pixel Frequency = 593, 24bit, Lane = 600",
            "Port4:new FRL2 Manual Trigger",
            "Port4:PlugTxStable",
            "Port4:FRL2 Success",
            "118:1,1,0,1920,0,2200,0,1, 1,0,8191,0,0,0,  0x2,0x22,0xed,0x1c,0x23",
        ]);

        await Assert.That(signals.Signal1).IsEqualTo(new VideoSignal(118, null, null, LinkMode.Frl, 2, true));
        await Assert.That(signals.OutputSignal).IsEqualTo(new VideoSignal(118, ColorFormat.YCbCr444, 24, LinkMode.Frl, 2, null));
        await Assert.That(signals.SettledSignalOf(1)).IsEqualTo(new VideoSignal(118, ColorFormat.YCbCr444, 24, LinkMode.Frl, 2, true));
        await Assert.That(signals.OutputSignal.Timing).IsEqualTo(new VideoTiming(new Resolution(3840, 2160), 120));
    }

    [Test]
    public async Task Tmds420_TheRealLines_Read420TmdsNoDsc()
    {
        var (signals, _) = Last(
        [
            "Port3:Rx FRL 2->0, set 1",
            "Port3:RxReceiving",
            "Port3:Get Vic = [76]",
            "Port4:Get Vic = [76]",
            "Port4:Y1Y0 = 3,2",
            "Port4:Rate 2->0",
            "Port4:Tx Pixel Frequency = 593, 24bit, Lane = 593",
            "Port4:Normal TMDS setup",
            "Port4:PlugTxStable",
            "118:1,1,0,1920,2160,2200,2250,120, 8,10,72,88,44,148,  0x4,0x0,0x0,0x0,0x20",
        ]);

        await Assert.That(signals.SettledSignalOf(1)).IsEqualTo(new VideoSignal(118, ColorFormat.YCbCr420, 24, LinkMode.Tmds, null, false));
    }

    [Test]
    public async Task Fallback_OnProd_IsDegraded_WithTheReasonsAndTheHint()
    {
        var (signals, active) = Last(Fixture("fortress-fallback.log"));

        var (status, mismatches) = SignalComparer.Compare(Fortress, signals.SettledSignalOf(active));

        await Assert.That(active).IsEqualTo(1);
        await Assert.That(status).IsEqualTo(SignalCheckStatus.Degraded);
        await Assert.That(mismatches.Select(m => m.Reason)).IsEquivalentTo(["4:2:0 instead of 4:4:4"]);
        await Assert.That(mismatches.Single().Hint).IsEqualTo(SignalComparer.ReplugHint);

        // After the second HPD toggle the PC's link isn't logged again: the input's link and DSC stay unknown, not
        // taken from the output's TMDS.
        await Assert.That(signals.Signal1.Link).IsNull();
        await Assert.That(signals.OutputSignal.Link).IsEqualTo(LinkMode.Tmds);
    }

    [Test]
    public async Task Replug_OnProd_EndsOk()
    {
        var (signals, active) = Last(Fixture("fortress-replug.log"));

        await Assert.That(signals.SettledSignalOf(active)).IsEqualTo(new VideoSignal(118, ColorFormat.YCbCr444, 24, LinkMode.Frl, 2, true));
        await Assert.That(SignalComparer.Compare(Fortress, signals.SettledSignalOf(active)).Status).IsEqualTo(SignalCheckStatus.Ok);
    }

    [Test]
    public async Task Replug_OnProd_NeverFlashesAWrongReason_WhileTheLinkTrains()
    {
        var lines = Fixture("fortress-replug.log");
        var powerUp = Array.FindIndex(lines, l => l.Contains("Port3 Power Up", StringComparison.Ordinal));

        var afterReplug = Replay(lines).Skip(powerUp)
            .Select(x => SignalComparer.Compare(Fortress, x.Signals.SettledSignalOf(x.Active)).Status)
            .Distinct()
            .ToList();

        await Assert.That(powerUp).IsGreaterThan(0);
        await Assert.That(afterReplug).IsEquivalentTo([SignalCheckStatus.Pending, SignalCheckStatus.Ok]);
    }

    [Test]
    public async Task TheTimingLine_IsNotRead()
    {
        var before = Last(["Port4:Get Vic = [76]"]).Signals;

        await Assert.That(SignalParser.Apply(before, "118:1,1,0,1920,0,2200,0,1, 1,0,8191,0,0,0,  0x2,0x22,0xed,0x1c,0x23")).IsEqualTo(before);
        await Assert.That(SignalParser.Apply(before, "16:1,1,0,1920,1080,2200,1125,60, 8,10,72,88,44,148,  0x4,0x0,0x0,0x0,0x20")).IsEqualTo(before);
    }

    [Test]
    public async Task AVicOutsideTheTable_HasNoTiming()
    {
        var signals = Last(["Port4:Get Vic = [7F]"]).Signals;

        await Assert.That(signals.OutputSignal.Vic).IsEqualTo(127);
        await Assert.That(signals.OutputSignal.Timing).IsNull();
    }

    [Test]
    public async Task ARoutingChange_ForgetsTheOutputsSignal_AndUnsettles()
    {
        var (settled, _) = Last(["Port3:RxReceiving", "Port4:Y1Y0 = 2,2", "Port4:PlugTxStable", "Port4:FRL2 Success"]);

        var routed = SignalParser.Apply(settled, "Routing Change Port2=>TxA", 1);

        await Assert.That(settled.Settled).IsTrue();
        await Assert.That(routed.OutputSignal).IsEqualTo(VideoSignal.Unknown);
        await Assert.That(routed.Settled).IsFalse();
    }

    [Test]
    public async Task OnlyTheActiveInputsPowerDown_ForgetsTheOutputsSignal()
    {
        var (settled, _) = Last(["Port3:RxReceiving", "Port4:Y1Y0 = 2,2", "Port4:PlugTxStable", "Port4:FRL2 Success"]);

        var other = SignalParser.Apply(settled, "--------------Port2 Power Down-----------", 1);
        var active = SignalParser.Apply(settled, "--------------Port3 Power Down-----------", 1);

        await Assert.That(other.OutputSignal).IsEqualTo(settled.OutputSignal);
        await Assert.That(active.OutputSignal).IsEqualTo(VideoSignal.Unknown);
        await Assert.That(active.Signal1).IsEqualTo(VideoSignal.Unknown);
    }

    [Test]
    public async Task ANewFrlRate_ForgetsDsc_UntilToldAgain()
    {
        var signals = Last(["Port3:Rx FRL 0->3, set 1", "Port3:DSC detected, 7", "Port3:Rx FRL 3->2, set 1"]).Signals;
        var same = SignalParser.Apply(signals with { Signal1 = signals.Signal1 with { Dsc = true } }, "Port3:Rx FRL 2->2, set 1");

        await Assert.That(signals.Signal1).IsEqualTo(new VideoSignal(null, null, null, LinkMode.Frl, 2, null));
        await Assert.That(same.Signal1.Dsc).IsTrue();
    }

    [Test]
    public async Task AnInputThatDoesntReceive_IsNotJudged()
    {
        var (signals, _) = Last(["Port3:PlugRxDetect", "Port3:Rx FRL 0->0, set 1", "Port4:Y1Y0 = 2,2", "Port4:PlugTxStable", "Port4:FRL2 Success"]);

        await Assert.That(signals.Settled).IsTrue();
        await Assert.That(signals.SettledSignalOf(1)).IsNull();
        await Assert.That(SignalComparer.Compare(Fortress, signals.SettledSignalOf(1)).Status).IsEqualTo(SignalCheckStatus.Pending);
    }

    [Test]
    public async Task AnInputsLink_IsShownOnlyWhileItReceives()
    {
        // test-kvm on 2026-12-08 with the monitor off: input 1 retrains every 5 s and never receives.
        var (looping, _) = Last(["Port3:Rx FRL 0->3, set 1", "--------------Port3 Power Down-----------", "Port3:PlugRxDetect", "Port3:Rx FRL 0->0, set 1"]);
        var (receiving, _) = Last(["Port3:PlugRxDetect", "Port3:Rx FRL 0->2, set 1", "Port3:DSC detected, 7", "Port3:RxReceiving", "Port3:Get Vic = [76]"]);

        await Assert.That(looping.Signal1.Link).IsEqualTo(LinkMode.Tmds);
        await Assert.That(looping.ShownSignalOf(1)).IsEqualTo(VideoSignal.Unknown);
        await Assert.That(receiving.ShownSignalOf(1)).IsEqualTo(new VideoSignal(118, null, null, LinkMode.Frl, 2, true));
    }

    [Test]
    public async Task UnknownFields_AreNotCompared()
    {
        var live = new VideoSignal(null, ColorFormat.YCbCr444, null, null, null, null);

        var (status, mismatches) = SignalComparer.Compare(Fortress with { Quantization = QuantizationRange.Full, DynamicRange = DynamicRange.Hdr10 }, live);

        await Assert.That(status).IsEqualTo(SignalCheckStatus.Ok);
        await Assert.That(mismatches).IsEmpty();
    }

    [Test]
    public async Task NoExpectedFieldTold_IsPending()
    {
        var live = new VideoSignal(null, null, null, null, null, null);

        await Assert.That(SignalComparer.Compare(new ExpectedSignal(ColorFormat: ColorFormat.YCbCr444), live).Status).IsEqualTo(SignalCheckStatus.Pending);
    }

    [Test]
    public async Task ARefreshOrResolutionMismatch_HintsAtTheDisplaySettings()
    {
        var live = new VideoSignal(97, ColorFormat.YCbCr444, 24, LinkMode.Frl, 2, true);

        var (status, mismatches) = SignalComparer.Compare(Fortress, live);

        await Assert.That(status).IsEqualTo(SignalCheckStatus.Degraded);
        await Assert.That(mismatches.Single().Reason).IsEqualTo("60 Hz instead of 120 Hz");
        await Assert.That(mismatches.Single().Hint).IsEqualTo(SignalComparer.SettingsHint);
    }

    [Test]
    public async Task UseCurrentAsExpected_TakesTheKnownFields()
    {
        var live = new VideoSignal(118, ColorFormat.YCbCr444, 24, LinkMode.Frl, 2, true);

        await Assert.That(ExpectedSignal.From(live)).IsEqualTo(Fortress);
        await Assert.That(ExpectedSignal.From(live with { Link = LinkMode.Tmds, Dsc = null })).IsEqualTo(Fortress with { Link = LinkMode.Tmds, FrlRate = null, Dsc = null });
    }
}
