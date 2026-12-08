namespace Olve.WebKVM.Switches;

/// <summary>A XIAO running ESPHome: the service connects to its web server at <paramref name="Address"/>.</summary>
public sealed record EspHomeConnection(Uri Address) : SwitchConnection;
