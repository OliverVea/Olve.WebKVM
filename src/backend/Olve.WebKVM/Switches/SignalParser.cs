using System.Text.RegularExpressions;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Reads an HDMI KVM's inputs and output from its controller's serial log (the KC-KVM842's GSV6705), one line at a
/// time. <c>PortN</c> is input 4 − N for N 0 to 3; <c>Port4</c> is the output. A line names its port and an event,
/// <c>Port3:RxReceiving</c>; any other line, or an event not listed here, leaves the signals as they were. The tokens
/// are the ones seen on the bench (2026-12-08); no unplug event has been seen, so a source goes back to
/// <see cref="InputSource.None"/> only on a port reset or power down.
/// </summary>
public static partial class SignalParser
{
    private const int OutputPort = 4;

    public static SwitchSignals Apply(SwitchSignals signals, string line)
    {
        var down = PowerDown().Match(line);
        if (down.Success)
        {
            return PortOf(down) == OutputPort ? signals : signals.WithSource(InputOf(PortOf(down)), InputSource.None);
        }

        var match = PortEvent().Match(line);
        if (!match.Success)
        {
            return signals;
        }

        var token = match.Groups["token"].Value;
        var port = PortOf(match);
        if (port == OutputPort)
        {
            return signals with { Output = Output(signals.Output, token) };
        }

        var input = InputOf(port);
        return signals.WithSource(input, Source(signals.SourceOf(input), token));
    }

    private static InputSource Source(InputSource current, string token) =>
        token switch
        {
            "PlugRxReset" => InputSource.None,
            "PlugRxDetect" or "PlugRxPlugged" => InputSource.Detected,
            "PlugRxInputLock" or "PlugRxStable" or "RxReceiving" => InputSource.Receiving,

            // The receiver lost the picture; the source is still plugged in.
            "RxFreerun" when current == InputSource.Receiving => InputSource.Detected,
            _ => current,
        };

    private static OutputSink Output(OutputSink current, string token) =>
        token switch
        {
            "PlugTxReset" => OutputSink.None,
            "PlugTxHpdAntiDither" or "PlugTxEnableTxCore" or "PlugTxEdid" or "PlugTxEdidManage"
                when current is OutputSink.Unknown or OutputSink.None => OutputSink.Connected,
            "PlugTxVideoUnlocked" => OutputSink.Connected,
            "PlugTxTransmitVideo" or "PlugTxStable" => OutputSink.Transmitting,
            _ => current,
        };

    private static int PortOf(Match match) => match.Groups["port"].Value[0] - '0';

    private static int InputOf(int port) => OutputPort - port;

    [GeneratedRegex("^Port(?<port>[0-4]):(?<token>[A-Za-z]+)")]
    private static partial Regex PortEvent();

    [GeneratedRegex("^-+Port(?<port>[0-4]) Power Down-+$")]
    private static partial Regex PowerDown();
}
