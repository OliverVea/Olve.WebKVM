namespace Olve.WebKVM.Switches;

/// <summary>The name an input goes by on the switch's buttons, e.g. the machine its cable comes from.</summary>
public sealed record InputLabel(int Input, string Label);
