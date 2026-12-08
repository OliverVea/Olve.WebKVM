using Olve.Utilities.Ids;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Signals;

public enum SignalCheckStatus
{
    Pending,
    Ok,
    Degraded,
}

public enum SignalField
{
    Resolution,
    RefreshHz,
    ColorFormat,
    ColorDepth,
    Link,
    FrlRate,
    Dsc,
    Quantization,
    DynamicRange,
}

/// <summary>One field of the live signal that differs from the expected one, worded for display.</summary>
public sealed record SignalMismatch(SignalField Field, string Expected, string Actual, string Reason, string Hint);

/// <summary>A switch's active input checked against the expected signal of the machine on it. Observed, never stored.</summary>
public sealed record SignalCheck(Id<KvmSwitch> SwitchId, int Input, Id<Machine> MachineId, SignalCheckStatus Status, IReadOnlyList<SignalMismatch> Mismatches)
{
    // The mismatches compare by value, so an unchanged check sends no event.
    public bool Equals(SignalCheck? other) =>
        other is not null
        && SwitchId == other.SwitchId
        && Input == other.Input
        && MachineId == other.MachineId
        && Status == other.Status
        && Mismatches.SequenceEqual(other.Mismatches);

    public override int GetHashCode() => HashCode.Combine(SwitchId, Input, MachineId, Status, Mismatches.Count);
}

/// <summary>
/// Compares a live signal with an expected one. Only a settled signal is judged, and only on the fields the log told:
/// an unknown field is never a mismatch.
/// </summary>
public static class SignalComparer
{
    public const string ReplugHint = "Replug the HDMI cable at the PC.";
    public const string SettingsHint = "Check the display settings on the PC.";

    /// <summary>The status and mismatches; <paramref name="live"/> is null while the signal hasn't settled.</summary>
    public static (SignalCheckStatus Status, IReadOnlyList<SignalMismatch> Mismatches) Compare(ExpectedSignal expected, VideoSignal? live)
    {
        if (live is null)
        {
            return (SignalCheckStatus.Pending, []);
        }

        var timing = live.Timing;
        var compared = 0;
        var mismatches = new List<SignalMismatch>();

        void Check<T>(SignalField field, T? want, T? have, Func<T, string> show, string hint)
            where T : struct
        {
            if (want is not { } w || have is not { } h)
            {
                return;
            }

            compared++;
            if (!EqualityComparer<T>.Default.Equals(w, h))
            {
                mismatches.Add(new SignalMismatch(field, show(w), show(h), $"{show(h)} instead of {show(w)}", hint));
            }
        }

        if (expected.Resolution is { } resolution && timing is not null)
        {
            compared++;
            if (resolution != timing.Resolution)
            {
                mismatches.Add(new SignalMismatch(
                    SignalField.Resolution,
                    Show(resolution),
                    Show(timing.Resolution),
                    $"{Show(timing.Resolution)} instead of {Show(resolution)}",
                    SettingsHint));
            }
        }

        Check(SignalField.RefreshHz, expected.RefreshHz, timing?.RefreshHz, hz => $"{hz} Hz", SettingsHint);
        Check(SignalField.ColorFormat, expected.ColorFormat, live.ColorFormat, Show, ReplugHint);
        Check(SignalField.ColorDepth, expected.ColorDepth, live.ColorDepth, bits => $"{bits}-bit", ReplugHint);
        Check(SignalField.Link, expected.Link, live.Link, Show, ReplugHint);
        Check(SignalField.FrlRate, expected.FrlRate, live.Link == LinkMode.Frl ? live.FrlRate : null, rate => $"FRL {rate}", ReplugHint);
        Check(SignalField.Dsc, expected.Dsc, live.Dsc, dsc => dsc ? "DSC" : "no DSC", ReplugHint);

        // The KC-KVM842's log never tells the quantization range or the dynamic range: never compared.
        return compared == 0 ? (SignalCheckStatus.Pending, [])
            : mismatches.Count > 0 ? (SignalCheckStatus.Degraded, mismatches)
            : (SignalCheckStatus.Ok, []);
    }

    public static string Show(Resolution resolution) => $"{resolution.Width}×{resolution.Height}";

    public static string Show(ColorFormat format) =>
        format switch
        {
            ColorFormat.Rgb => "RGB",
            ColorFormat.YCbCr422 => "4:2:2",
            ColorFormat.YCbCr444 => "4:4:4",
            _ => "4:2:0",
        };

    public static string Show(LinkMode link) => link == LinkMode.Frl ? "FRL" : "TMDS";
}
