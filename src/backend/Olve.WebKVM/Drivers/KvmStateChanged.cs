namespace Olve.WebKVM.Drivers;

/// <summary>The switch's active input changed (JP1's SW strobe, then GPIO1/GPIO2).</summary>
public sealed record KvmStateChanged(int ActiveInput) : KvmEvent;
