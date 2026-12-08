using Olve.WebKVM.Devices;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Signals;

namespace Olve.WebKVM.Switches;

/// <summary>
/// A switch, whether the service is connected to its XIAO, and its observed state; null while unknown. A device switch
/// also shows its device (<see cref="Device"/>).
/// </summary>
public sealed record SwitchReading(KvmSwitch Switch, bool Connected, KvmState? State)
{
    /// <summary>A device switch's device, as its <c>connection</c> shows it; null for an ESPHome switch.</summary>
    public DeviceView? Device { get; init; }

    /// <summary>Its inputs and output as its serial log last told them.</summary>
    public SwitchSignals Signals { get; init; } = SwitchSignals.Unknown;

    /// <summary>Its active input checked against the expected signal of the machine on it; null when none expects one.</summary>
    public SignalCheck? SignalCheck { get; init; }
}
