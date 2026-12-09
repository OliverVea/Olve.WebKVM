namespace Olve.WebKVM.Switches;

/// <summary>An input's source as the switch's serial log last told it (<see cref="SignalParser"/>).</summary>
public enum InputSource
{
    Unknown,

    /// <summary>No source detected: nothing plugged in, or what is plugged in has no power.</summary>
    None,

    /// <summary>A source is plugged in but sends no picture.</summary>
    Detected,

    /// <summary>A source keeps training the link but never sends a picture, usually a PC whose display sleeps.</summary>
    NoVideo,

    /// <summary>The input receives a picture.</summary>
    Receiving,
}
