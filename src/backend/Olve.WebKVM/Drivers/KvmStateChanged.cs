namespace Olve.WebKVM.Drivers;

/// <summary>
/// The switch's state: the first event of every stream, then one per change (power, or the active input after
/// JP1's SW strobe and GPIO1/GPIO2).
/// </summary>
public sealed record KvmStateChanged(KvmState State) : DriverEvent;
