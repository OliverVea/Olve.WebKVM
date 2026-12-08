using Olve.Results;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Signals;

internal static class SignalMapping
{
    public static Contract.VideoSignal ToContract(this VideoSignal signal)
    {
        var timing = signal.Timing;
        return new Contract.VideoSignal
        {
            Vic = signal.Vic,
            Resolution = timing?.Resolution.ToContract(),
            RefreshHz = timing?.RefreshHz,
            ColorFormat = signal.ColorFormat?.ToContract(),
            ColorDepth = signal.ColorDepth,
            Link = signal.Link?.ToContract(),
            FrlRate = signal.Link == LinkMode.Frl ? signal.FrlRate : null,
            Dsc = signal.Dsc,
            Quantization = null,
            DynamicRange = null,
        };
    }

    public static Contract.SignalCheck ToContract(this SignalCheck check) => new()
    {
        SwitchId = check.SwitchId,
        Input = check.Input,
        MachineId = check.MachineId,
        Status = check.Status switch
        {
            SignalCheckStatus.Ok => Contract.SignalCheckStatus.Ok,
            SignalCheckStatus.Degraded => Contract.SignalCheckStatus.Degraded,
            _ => Contract.SignalCheckStatus.Pending,
        },
        Mismatches = [.. check.Mismatches.Select(m => new Contract.SignalMismatch
        {
            Field = m.Field switch
            {
                SignalField.Resolution => Contract.SignalField.Resolution,
                SignalField.RefreshHz => Contract.SignalField.RefreshHz,
                SignalField.ColorFormat => Contract.SignalField.ColorFormat,
                SignalField.ColorDepth => Contract.SignalField.ColorDepth,
                SignalField.Link => Contract.SignalField.Link,
                SignalField.FrlRate => Contract.SignalField.FrlRate,
                SignalField.Dsc => Contract.SignalField.Dsc,
                SignalField.Quantization => Contract.SignalField.Quantization,
                _ => Contract.SignalField.DynamicRange,
            },
            Expected = m.Expected,
            Actual = m.Actual,
            Reason = m.Reason,
            Hint = m.Hint,
        })],
    };

    public static Contract.SignalDegradedEvent ToDegradedEvent(this SignalCheck check)
    {
        var body = check.ToContract();
        return new Contract.SignalDegradedEvent
        {
            SwitchId = body.SwitchId,
            Input = body.Input,
            MachineId = body.MachineId,
            Status = body.Status,
            Mismatches = body.Mismatches,
        };
    }

    public static IReadOnlyList<Contract.MachineExpectedSignal> ToContract(this IReadOnlyList<MachineExpectedSignal> expected) =>
        [.. expected.Select(e => new Contract.MachineExpectedSignal { SwitchId = e.SwitchId, Signal = e.Signal.ToContract() })];

    public static Contract.ExpectedSignal ToContract(this ExpectedSignal signal) => new()
    {
        Resolution = signal.Resolution?.ToContract(),
        RefreshHz = signal.RefreshHz,
        ColorFormat = signal.ColorFormat?.ToContract(),
        ColorDepth = signal.ColorDepth,
        Link = signal.Link?.ToContract(),
        FrlRate = signal.FrlRate,
        Dsc = signal.Dsc,
        Quantization = signal.Quantization switch
        {
            QuantizationRange.Full => Contract.QuantizationRange.Full,
            QuantizationRange.Limited => Contract.QuantizationRange.Limited,
            _ => null,
        },
        DynamicRange = signal.DynamicRange switch
        {
            DynamicRange.Sdr => Contract.DynamicRange.Sdr,
            DynamicRange.Hdr10 => Contract.DynamicRange.Hdr10,
            DynamicRange.Hlg => Contract.DynamicRange.Hlg,
            _ => null,
        },
    };

    public static ExpectedSignal ToExpected(this Contract.ExpectedSignal signal) => new(
        signal.Resolution is { } r ? new Resolution(r.Width, r.Height) : null,
        signal.RefreshHz,
        signal.ColorFormat switch
        {
            Contract.ColorFormat.Rgb => ColorFormat.Rgb,
            Contract.ColorFormat.Ycbcr422 => ColorFormat.YCbCr422,
            Contract.ColorFormat.Ycbcr444 => ColorFormat.YCbCr444,
            Contract.ColorFormat.Ycbcr420 => ColorFormat.YCbCr420,
            _ => null,
        },
        signal.ColorDepth,
        signal.Link switch
        {
            Contract.LinkMode.Tmds => LinkMode.Tmds,
            Contract.LinkMode.Frl => LinkMode.Frl,
            _ => null,
        },
        signal.FrlRate,
        signal.Dsc,
        signal.Quantization switch
        {
            Contract.QuantizationRange.Full => QuantizationRange.Full,
            Contract.QuantizationRange.Limited => QuantizationRange.Limited,
            _ => null,
        },
        signal.DynamicRange switch
        {
            Contract.DynamicRange.Sdr => DynamicRange.Sdr,
            Contract.DynamicRange.Hdr10 => DynamicRange.Hdr10,
            Contract.DynamicRange.Hlg => DynamicRange.Hlg,
            _ => null,
        });

    /// <summary>
    /// The machine's expected signals from the contract: a problem for one on a switch the machine doesn't sit on, two on
    /// one switch, or one with no field.
    /// </summary>
    public static Result<IReadOnlyList<MachineExpectedSignal>> ToExpectedSignals(
        this IReadOnlyList<Contract.MachineExpectedSignal> expected,
        IReadOnlyList<SwitchTarget> inputs)
    {
        var problems = new List<Result>();
        foreach (var twice in expected.GroupBy(e => e.SwitchId).Where(g => g.Count() > 1))
        {
            problems.Add(new ResultProblem("'expectedSignals' has more than one signal on switch '{0}'.", twice.Key.Value.Value));
        }

        foreach (var e in expected.Where(e => inputs.All(t => t.SwitchId != e.SwitchId)))
        {
            problems.Add(new ResultProblem("'expectedSignals' names switch '{0}', which isn't in 'inputs'.", e.SwitchId.Value.Value));
        }

        var mapped = expected.Select(e => new MachineExpectedSignal(e.SwitchId, e.Signal.ToExpected())).ToList();
        foreach (var e in mapped.Where(e => e.Signal.IsEmpty))
        {
            problems.Add(new ResultProblem("The expected signal on switch '{0}' has no field.", e.SwitchId.Value.Value));
        }

        if (Result.Concat([.. problems]).TryPickProblems(out var found))
        {
            return found;
        }

        return mapped;
    }

    private static Contract.Resolution ToContract(this Resolution resolution) => new() { Width = resolution.Width, Height = resolution.Height };

    private static Contract.ColorFormat ToContract(this ColorFormat format) =>
        format switch
        {
            ColorFormat.Rgb => Contract.ColorFormat.Rgb,
            ColorFormat.YCbCr422 => Contract.ColorFormat.Ycbcr422,
            ColorFormat.YCbCr444 => Contract.ColorFormat.Ycbcr444,
            _ => Contract.ColorFormat.Ycbcr420,
        };

    private static Contract.LinkMode ToContract(this LinkMode link) => link == LinkMode.Frl ? Contract.LinkMode.Frl : Contract.LinkMode.Tmds;
}
