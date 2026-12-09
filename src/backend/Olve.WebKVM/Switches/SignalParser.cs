using System.Globalization;
using System.Text.RegularExpressions;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Reads an HDMI KVM's inputs and output from its controller's serial log (the KC-KVM842's GSV6705), one line at a
/// time. <c>PortN</c> is input 4 − N for N 0 to 3; <c>Port4</c> is the output. A line names its port and an event,
/// <c>Port3:RxReceiving</c>; any other line, or an event not listed here, leaves the signals as they were. The tokens
/// are the ones seen on the bench (2026-12-08) and in prod's log (2026-12-09); no unplug event has been seen, so a
/// source goes back to <see cref="InputSource.None"/> only on a port reset or power down.
/// <para>
/// The HDMI signal (docs/design/signal-check.md): <c>Get Vic = [76]</c> is the CTA-861 code in hex, on any port;
/// <c>Y1Y0 = a,b</c> (only <c>a</c> is read), <c>Tx Pixel Frequency = …, 24bit</c>, <c>FRLn Success</c> and
/// <c>Normal TMDS setup</c> on the output; <c>Rx FRL a->b</c> and <c>DSC detected</c> on an input. A
/// <c>Routing Change</c> or <c>PlugTxReset</c> forgets the output's signal and the output's <c>Rate a->b</c> its link,
/// until the output tells them again; an input's power down forgets its signal, and the active input's the output's. The timing line
/// (<c>118:1,1,0,1920,…</c>) isn't read: with FRL and DSC its fields are zeros.
/// </para>
/// <para>
/// Retries that never succeed (test-kvm, 2026-12-09): an input whose PC sleeps powers down and up about every 5 s,
/// each round ending <c>RxHpd Toggled</c> without a lock; an output that can't train its link to the monitor logs
/// <c>FRLn Fail</c> about every 0.6 s. <see cref="Repeats"/> of either, with no lock or trained link between, shows
/// <see cref="InputSource.NoVideo"/> or <see cref="OutputSink.Failing"/>, which the retry's own lines don't change. A
/// normal retrain logs one <c>FRLn Fail</c> before <c>FRLn Success</c>, and an awake PC at most two toggles.
/// </para>
/// </summary>
public static partial class SignalParser
{
    /// <summary>How many failed retries in a row show an input with no video, or a failing output.</summary>
    public const int Repeats = 3;

    private const int OutputPort = 4;

    /// <summary>The signals after <paramref name="line"/>, the active input unknown.</summary>
    public static SwitchSignals Apply(SwitchSignals signals, string line) => Apply(signals, line, null);

    /// <summary>
    /// The signals after <paramref name="line"/>. <paramref name="activeInput"/> is the switch's active input when known:
    /// its power down forgets the output's signal too, which carried its picture.
    /// </summary>
    public static SwitchSignals Apply(SwitchSignals signals, string line, int? activeInput)
    {
        var down = PowerDown().Match(line);
        if (down.Success)
        {
            var port = PortOf(down);
            if (port == OutputPort)
            {
                return signals;
            }

            var downInput = InputOf(port);
            var kept = signals.SourceOf(downInput) == InputSource.NoVideo ? InputSource.NoVideo : InputSource.None;
            var after = signals.WithSource(downInput, kept).WithSignal(downInput, VideoSignal.Unknown);
            return downInput == activeInput ? after with { OutputSignal = VideoSignal.Unknown } : after;
        }

        if (RoutingChange().IsMatch(line))
        {
            return signals with { OutputSignal = VideoSignal.Unknown, Toggles1 = 0, Toggles2 = 0, Toggles3 = 0, Toggles4 = 0 };
        }

        if (HpdToggled().Match(line) is { Success: true } toggled)
        {
            var toggledInput = InputOf(PortOf(toggled));
            var toggles = Math.Min(signals.TogglesOf(toggledInput) + 1, Repeats);
            var counted = signals.WithToggles(toggledInput, toggles);
            return toggles == Repeats ? counted.WithSource(toggledInput, InputSource.NoVideo) : counted;
        }

        var video = Video(signals, line);
        if (video is not null)
        {
            return video;
        }

        var match = PortEvent().Match(line);
        if (!match.Success)
        {
            return signals;
        }

        var token = match.Groups["token"].Value;
        var eventPort = PortOf(match);
        if (eventPort == OutputPort)
        {
            var output = signals with { Output = Output(signals.Output, token) };
            return token == "PlugTxReset" ? output with { OutputSignal = VideoSignal.Unknown, OutputFails = 0 } : output;
        }

        var input = InputOf(eventPort);
        var source = Source(signals.SourceOf(input), token);
        var sourced = signals.WithSource(input, source);
        return source is InputSource.Receiving or InputSource.None ? sourced.WithToggles(input, 0) : sourced;
    }

    // The signal lines; null for any other line.
    private static SwitchSignals? Video(SwitchSignals signals, string line)
    {
        if (Vic().Match(line) is { Success: true } vic)
        {
            var code = int.Parse(vic.Groups["vic"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return Update(signals, PortOf(vic), s => s with { Vic = code });
        }

        if (ColorFormatLine().Match(line) is { Success: true } format)
        {
            var colorFormat = format.Groups["y"].Value switch
            {
                "0" => ColorFormat.Rgb,
                "1" => ColorFormat.YCbCr422,
                "2" => ColorFormat.YCbCr444,
                _ => ColorFormat.YCbCr420,
            };
            return signals with { OutputSignal = signals.OutputSignal with { ColorFormat = colorFormat } };
        }

        if (PixelFrequency().Match(line) is { Success: true } pixel)
        {
            var depth = int.Parse(pixel.Groups["bits"].Value, CultureInfo.InvariantCulture);
            return signals with { OutputSignal = signals.OutputSignal with { ColorDepth = depth } };
        }

        if (FrlSuccess().Match(line) is { Success: true } frl)
        {
            var rate = frl.Groups["rate"].Value[0] - '0';
            return Trained(signals) with { OutputSignal = signals.OutputSignal with { Link = LinkMode.Frl, FrlRate = rate } };
        }

        if (NormalTmds().IsMatch(line))
        {
            return Trained(signals) with { OutputSignal = signals.OutputSignal with { Link = LinkMode.Tmds, FrlRate = null } };
        }

        if (FrlFail().IsMatch(line))
        {
            var fails = Math.Min(signals.OutputFails + 1, Repeats);
            return signals with { OutputFails = fails, Output = fails == Repeats ? OutputSink.Failing : signals.Output };
        }

        if (OutputRate().IsMatch(line))
        {
            return signals with { OutputSignal = signals.OutputSignal with { Link = null, FrlRate = null } };
        }

        if (RxFrl().Match(line) is { Success: true } rx)
        {
            var from = rx.Groups["from"].Value[0] - '0';
            var to = rx.Groups["to"].Value[0] - '0';
            return Update(signals, PortOf(rx), s => to == 0
                ? s with { Link = LinkMode.Tmds, FrlRate = null, Dsc = false }

                // DSC is told after the link trains; a new rate forgets it until then.
                : s with { Link = LinkMode.Frl, FrlRate = to, Dsc = from == to ? s.Dsc : null });
        }

        if (DscDetected().Match(line) is { Success: true } dsc)
        {
            return Update(signals, PortOf(dsc), s => s with { Dsc = true });
        }

        return null;
    }

    // The output's link trained: a failing output transmits again.
    private static SwitchSignals Trained(SwitchSignals signals) =>
        signals with
        {
            OutputFails = 0,
            Output = signals.Output == OutputSink.Failing ? OutputSink.Transmitting : signals.Output,
        };

    private static SwitchSignals Update(SwitchSignals signals, int port, Func<VideoSignal, VideoSignal> change) =>
        port == OutputPort
            ? signals with { OutputSignal = change(signals.OutputSignal) }
            : signals.WithSignal(InputOf(port), change(signals.SignalOf(InputOf(port))));

    private static InputSource Source(InputSource current, string token) =>
        token switch
        {
            "PlugRxReset" => InputSource.None,

            // A source with no video passes through these on every retry.
            "PlugRxDetect" or "PlugRxPlugged" or "RxFreerun" when current == InputSource.NoVideo => current,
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

            // A failing output's retry passes through these on every round.
            "PlugTxVideoUnlocked" or "PlugTxTransmitVideo" or "PlugTxStable" when current == OutputSink.Failing => current,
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

    [GeneratedRegex("^Routing Change Port[0-3]=>TxA")]
    private static partial Regex RoutingChange();

    [GeneratedRegex(@"^Port(?<port>[0-4]):Get Vic = \[(?<vic>[0-9A-Fa-f]{1,2})\]")]
    private static partial Regex Vic();

    [GeneratedRegex("^Port4:Y1Y0 = (?<y>[0-3]),")]
    private static partial Regex ColorFormatLine();

    [GeneratedRegex(@"^Port4:Tx Pixel Frequency = \d+, (?<bits>24|30|36|48)bit")]
    private static partial Regex PixelFrequency();

    [GeneratedRegex("^Port4:FRL(?<rate>[1-6]) Success")]
    private static partial Regex FrlSuccess();

    [GeneratedRegex(@"^Port4:FRL[1-6] Fail\s*$")]
    private static partial Regex FrlFail();

    [GeneratedRegex("^Port(?<port>[0-3]):RxHpd Toggled")]
    private static partial Regex HpdToggled();

    [GeneratedRegex("^Port4:Normal TMDS setup")]
    private static partial Regex NormalTmds();

    [GeneratedRegex(@"^Port4:Rate \d->\d")]
    private static partial Regex OutputRate();

    [GeneratedRegex(@"^Port(?<port>[0-3]):Rx FRL (?<from>[0-6])->(?<to>[0-6])")]
    private static partial Regex RxFrl();

    [GeneratedRegex("^Port(?<port>[0-3]):DSC detected")]
    private static partial Regex DscDetected();
}
