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

    /// <summary>A monitor is on the output, but the link to it doesn't train.</summary>
    Failing,
}

/// <summary>Why an output is <see cref="OutputSink.Failing"/>, and what usually brings it back.</summary>
public static class OutputFailures
{
    public const string Reason = "Can't reach the monitor";
    public const string Hint = "Power-cycle the monitor or replug its HDMI.";

    public static Contract.OutputFailure ToContract() => new() { Reason = Reason, Hint = Hint };
}
