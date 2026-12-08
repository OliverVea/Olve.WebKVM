namespace Olve.WebKVM.Drivers;

/// <summary>One line of the switch controller's serial debug log (the serial header's TX).</summary>
public sealed record KvmLogLine(string Text) : DriverEvent;
