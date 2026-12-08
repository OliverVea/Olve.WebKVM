namespace Olve.WebKVM.Drivers;

/// <summary>
/// The XIAO answered and its event stream is open. Its state follows when it has one; a XIAO whose firmware does not
/// read the switch's state sends none, and the switch stays unknown.
/// </summary>
public sealed record XiaoConnected : DriverEvent;
