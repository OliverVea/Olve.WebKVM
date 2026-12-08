using Olve.Utilities.Ids;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Signals;

/// <summary>The signal a machine should send on one switch; a null field isn't checked.</summary>
public sealed record ExpectedSignal(
    Resolution? Resolution = null,
    int? RefreshHz = null,
    ColorFormat? ColorFormat = null,
    int? ColorDepth = null,
    LinkMode? Link = null,
    int? FrlRate = null,
    bool? Dsc = null,
    QuantizationRange? Quantization = null,
    DynamicRange? DynamicRange = null)
{
    public bool IsEmpty => this == new ExpectedSignal();

    /// <summary>The known fields of <paramref name="live"/>: "use current as expected".</summary>
    public static ExpectedSignal From(VideoSignal live) => new(
        live.Timing?.Resolution,
        live.Timing?.RefreshHz,
        live.ColorFormat,
        live.ColorDepth,
        live.Link,
        live.Link == LinkMode.Frl ? live.FrlRate : null,
        live.Dsc);
}

/// <summary>A machine's expected signal on one of the switches it sits on.</summary>
public sealed record MachineExpectedSignal(Id<KvmSwitch> SwitchId, ExpectedSignal Signal);
