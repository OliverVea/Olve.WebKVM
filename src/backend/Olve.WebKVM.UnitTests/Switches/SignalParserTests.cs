using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public sealed class SignalParserTests
{
    // From the bench capture of 2026-12-08 (kvm-serial-video-ok): the KVM boots with nothing plugged in, then a monitor
    // goes on HDMI OUT, then a live source on input 1 (Port3). Lines the parser must pass over are kept in.
    private static readonly string[] Boot =
    [
        "Port1:RxReset",
        "--------------Port3 Power Down-----------",
        "Port3:PlugRxReset",
        "Port3:RxReset",
        "Port4:Set TMDS to 0...",
        "Port4:PlugTxReset",
        "--------------Port0 Power Down-----------",
        "Port0:PlugRxPullDownHpd",
        "Port0:RxDetect",
        "--------------Port1 Power Down-----------",
        "Port1:RxDetect",
        "--------------Port2 Power Down-----------",
        "Port2:RxDetect",
        "Port0 Writes EDID RAM1, [255]=0xe4 .",
        "Port0:RxFreerun",
        "Port3:RxFreerun",
    ];

    private static readonly string[] MonitorPlugged =
    [
        "Port4:PlugTxHpdAntiDither",
        "Port4:PlugTxEnableTxCore",
        "Port4:PlugTxEdid",
        "Port4:Read Segment 0-1",
        "Port4:PlugTxEdidManage",
        "Port4:ReRead Edid From TxARam",
        "Port3 Edid Manage: Read Port4 EDID",
    ];

    private static readonly string[] SourcePlugged =
    [
        "---------------Port3 Power Up------------",
        "Port3:PlugRxDetect",
        "Port3:Rx Lane Frequency = 315",
        "Port3:PlugRxPlugged",
        "Port3:Lock h1-1,v0-0",
        "Port3:PlugRxInputLock",
        "Port3:RxReceiving",
        "Port3:PlugRxStable",
        "Port4:AVMUTE Disable...",
        "Port4:PlugTxTransmitVideo",
        "Port4:PlugTxVideoUnlocked",
        "Port4:PlugTxTransmitVideo",
        "Port4:PlugTxStable",
    ];

    private static SwitchSignals Read(IEnumerable<string> lines, SwitchSignals? from = null) =>
        lines.Aggregate(from ?? SwitchSignals.Unknown, SignalParser.Apply);

    [Test]
    public async Task Boot_NothingPluggedIn_NoSourcesAndNoMonitor()
    {
        await Assert.That(Read(Boot)).IsEqualTo(new SwitchSignals(InputSource.None, InputSource.None, InputSource.None, InputSource.None, OutputSink.None));
    }

    [Test]
    public async Task MonitorPlugged_TheOutputIsConnected()
    {
        await Assert.That(Read([.. Boot, .. MonitorPlugged]).Output).IsEqualTo(OutputSink.Connected);
    }

    [Test]
    public async Task SourcePlugged_Input1Receives_AndTheMonitorShowsIt()
    {
        await Assert.That(Read([.. Boot, .. MonitorPlugged, .. SourcePlugged]))
            .IsEqualTo(new SwitchSignals(InputSource.Receiving, InputSource.None, InputSource.None, InputSource.None, OutputSink.Transmitting));
    }

    [Test]
    [Arguments(0, 4)]
    [Arguments(1, 3)]
    [Arguments(2, 2)]
    [Arguments(3, 1)]
    public async Task PortN_IsInput4MinusN(int port, int input)
    {
        var signals = Read([$"Port{port}:PlugRxDetect"]);

        await Assert.That(signals.SourceOf(input)).IsEqualTo(InputSource.Detected);
        await Assert.That(signals.Output).IsEqualTo(OutputSink.Unknown);
    }

    [Test]
    public async Task RxFreerun_WhileReceiving_IsDetected_ButLeavesNoneAlone()
    {
        await Assert.That(Read(["Port3:RxReceiving", "Port3:RxFreerun"]).Input1).IsEqualTo(InputSource.Detected);
        await Assert.That(Read(["Port3:PlugRxReset", "Port3:RxFreerun"]).Input1).IsEqualTo(InputSource.None);
    }

    [Test]
    public async Task PlugRxReset_IsNone()
    {
        await Assert.That(Read(["Port2:RxReceiving", "Port2:PlugRxReset"]).Input2).IsEqualTo(InputSource.None);
    }

    [Test]
    public async Task OutputSetupTokens_DontUndoTransmitting()
    {
        await Assert.That(Read(["Port4:PlugTxTransmitVideo", "Port4:PlugTxEdid", "Port4:PlugTxHpdAntiDither"]).Output).IsEqualTo(OutputSink.Transmitting);
    }

    [Test]
    [Arguments("Port1:RxRese")]
    [Arguments("Rx 3 Generated Edid Start:")]
    [Arguments("Routing Change Port0=>TxA")]
    [Arguments("Port3:Lock h1-1,v0-1")]
    [Arguments("Port5:RxReceiving")]
    [Arguments("KC_KVM8401BA_GSV6705_APMCC_4X1_1L")]
    public async Task OtherLines_ChangeNothing(string line)
    {
        var before = Read(["Port3:RxReceiving", "Port4:PlugTxTransmitVideo"]);

        await Assert.That(SignalParser.Apply(before, line)).IsEqualTo(before);
    }
}
