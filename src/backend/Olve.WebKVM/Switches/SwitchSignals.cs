namespace Olve.WebKVM.Switches;

/// <summary>
/// What a switch's serial log last told of its inputs' sources and its output's monitor, and of the HDMI signal on
/// each. One field per input (no switch has more than 4), so two readings compare by value and an unchanged one writes
/// no observation.
/// </summary>
public sealed record SwitchSignals(InputSource Input1, InputSource Input2, InputSource Input3, InputSource Input4, OutputSink Output)
{
    /// <summary>Nothing told: after a connect, and whenever the switch is off or starting.</summary>
    public static readonly SwitchSignals Unknown =
        new(InputSource.Unknown, InputSource.Unknown, InputSource.Unknown, InputSource.Unknown, OutputSink.Unknown);

    public VideoSignal Signal1 { get; init; } = VideoSignal.Unknown;

    public VideoSignal Signal2 { get; init; } = VideoSignal.Unknown;

    public VideoSignal Signal3 { get; init; } = VideoSignal.Unknown;

    public VideoSignal Signal4 { get; init; } = VideoSignal.Unknown;

    public VideoSignal OutputSignal { get; init; } = VideoSignal.Unknown;

    /// <summary>
    /// Each input's <c>RxHpd Toggled</c> since it last locked or the switch last routed; it shows
    /// <see cref="InputSource.NoVideo"/> at <see cref="SignalParser.Repeats"/>, where the count stops.
    /// </summary>
    public int Toggles1 { get; init; }

    public int Toggles2 { get; init; }

    public int Toggles3 { get; init; }

    public int Toggles4 { get; init; }

    /// <summary>
    /// The output's <c>FRLn Fail</c> since its link last trained; it shows <see cref="OutputSink.Failing"/> at
    /// <see cref="SignalParser.Repeats"/>, where the count stops.
    /// </summary>
    public int OutputFails { get; init; }

    /// <summary>
    /// The output's signal has settled: it transmits, and its link mode is told. Both lock sequences pass through
    /// passing values first (<c>Rx FRL 0->0</c>, <c>Rate 2->0</c>), so nothing is judged before this.
    /// </summary>
    public bool Settled => Output == OutputSink.Transmitting && OutputSignal.Link is not null;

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

    public int TogglesOf(int input) =>
        input switch
        {
            1 => Toggles1,
            2 => Toggles2,
            3 => Toggles3,
            4 => Toggles4,
            _ => 0,
        };

    public SwitchSignals WithToggles(int input, int toggles) =>
        input switch
        {
            1 => this with { Toggles1 = toggles },
            2 => this with { Toggles2 = toggles },
            3 => this with { Toggles3 = toggles },
            4 => this with { Toggles4 = toggles },
            _ => this,
        };

    public VideoSignal SignalOf(int input) =>
        input switch
        {
            1 => Signal1,
            2 => Signal2,
            3 => Signal3,
            4 => Signal4,
            _ => VideoSignal.Unknown,
        };

    /// <summary>
    /// The input's signal as shown: its link, FRL rate and DSC only while it receives. A port that is still training
    /// logs <c>Rx FRL 0->0</c> on every power-up, which reads as TMDS without being one.
    /// </summary>
    public VideoSignal ShownSignalOf(int input) =>
        SourceOf(input) == InputSource.Receiving
            ? SignalOf(input)
            : SignalOf(input) with { Link = null, FrlRate = null, Dsc = null };

    public SwitchSignals WithSignal(int input, VideoSignal signal) =>
        input switch
        {
            1 => this with { Signal1 = signal },
            2 => this with { Signal2 = signal },
            3 => this with { Signal3 = signal },
            4 => this with { Signal4 = signal },
            _ => this,
        };

    /// <summary>
    /// The active input's signal (<see cref="VideoSignal.Active"/>) once it has settled and the input receives (a
    /// relocking input passes through <c>Rx FRL 0->0</c>); null before.
    /// </summary>
    public VideoSignal? SettledSignalOf(int activeInput) =>
        Settled && SourceOf(activeInput) == InputSource.Receiving ? VideoSignal.Active(SignalOf(activeInput), OutputSignal) : null;
}
