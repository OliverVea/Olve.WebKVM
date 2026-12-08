namespace Olve.WebKVM.Switches;

/// <summary>
/// What a switch's serial log last told of its inputs' sources and its output's monitor. One field per input (no
/// switch has more than 4), so two readings compare by value and an unchanged one writes no observation.
/// </summary>
public sealed record SwitchSignals(InputSource Input1, InputSource Input2, InputSource Input3, InputSource Input4, OutputSink Output)
{
    /// <summary>Nothing told: after a connect, and whenever the switch is off or starting.</summary>
    public static readonly SwitchSignals Unknown =
        new(InputSource.Unknown, InputSource.Unknown, InputSource.Unknown, InputSource.Unknown, OutputSink.Unknown);

    public InputSource SourceOf(int input) =>
        input switch
        {
            1 => Input1,
            2 => Input2,
            3 => Input3,
            4 => Input4,
            _ => InputSource.Unknown,
        };

    public SwitchSignals WithSource(int input, InputSource source) =>
        input switch
        {
            1 => this with { Input1 = source },
            2 => this with { Input2 = source },
            3 => this with { Input3 = source },
            4 => this with { Input4 = source },
            _ => this,
        };
}
