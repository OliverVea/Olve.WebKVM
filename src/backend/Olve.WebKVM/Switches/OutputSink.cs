namespace Olve.WebKVM.Switches;

/// <summary>The output's monitor as the switch's serial log last told it (<see cref="SignalParser"/>).</summary>
public enum OutputSink
{
    Unknown,

    /// <summary>No monitor on the output.</summary>
    None,

    /// <summary>A monitor is on the output; no picture goes out to it.</summary>
    Connected,

    /// <summary>A picture goes out to the monitor.</summary>
    Transmitting,
}
