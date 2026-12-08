namespace Olve.WebKVM.Drivers;

/// <summary>Where a <see cref="KvmLogLine"/> comes from.</summary>
public enum KvmLogSource
{
    /// <summary>The switch controller's serial debug log (the serial header's TX), one line per chunk.</summary>
    Serial,

    /// <summary>The XIAO's own one-liners about the switch (ESPHome log tag <c>kvm</c>): power, input changes, presses.</summary>
    Xiao,
}

/// <summary>
/// One line of a switch's log. A numbered <see cref="KvmLogSource.Serial"/> line says where it sits: <see cref="Boot"/>
/// changes when the XIAO restarts, and a jump in <see cref="Sequence"/> means lines were missed. A XIAO sends its
/// latest chunk again on every connect, so a line can repeat across reconnects; the numbers tell.
/// </summary>
public sealed record KvmLogLine(KvmLogSource Source, string Text) : DriverEvent
{
    /// <summary>The XIAO's boot, 4 hex digits picked at random per start; null when the line carries none.</summary>
    public string? Boot { get; init; }

    /// <summary>The line's number within <see cref="Boot"/>, from 1; null when the line carries none.</summary>
    public long? Sequence { get; init; }

    /// <summary>Sent again, with its original numbers, by the XIAO's "Replay KVM log" button.</summary>
    public bool Replay { get; init; }
}
