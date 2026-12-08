using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Olve.Results;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests;

/// <summary>
/// A driver a test steers: its power, whether the XIAO answers, whether it reports the switch's state, whether a press
/// takes effect, a gate a press waits on, and what its event stream yields after the current state.
/// <see cref="PressStarted"/> completes when a press reaches the driver.
/// </summary>
public sealed class FakeKvmDriver : IKvmDriver
{
    private readonly Lock _lock = new();
    private readonly List<int> _presses = [];
    private readonly List<KvmSwitch> _pressed = [];

    public KvmPower Power { get; set; } = KvmPower.On;

    public int ActiveInput { get; set; } = 1;

    public bool Unreachable { get; set; }

    /// <summary>Whether the event stream starts with the current state; without it, the stream yields only <see cref="Events"/>.</summary>
    public bool ReportsState { get; set; } = true;

    /// <summary>Whether a press changes the input, and the event stream reports the change.</summary>
    public bool TakesPresses { get; set; } = true;

    /// <summary>When set, a press waits for it to complete.</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>What the next event stream yields after the current state; completing it ends that stream.</summary>
    public Channel<DriverEvent> Events { get; set; } = Channel.CreateUnbounded<DriverEvent>();

    public TaskCompletionSource PressStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public KvmState State => new(Power, Power == KvmPower.On ? ActiveInput : null);

    public IReadOnlyList<int> Presses
    {
        get
        {
            lock (_lock)
            {
                return [.. _presses];
            }
        }
    }

    /// <summary>The switch as each press got it.</summary>
    public IReadOnlyList<KvmSwitch> Pressed
    {
        get
        {
            lock (_lock)
            {
                return [.. _pressed];
            }
        }
    }

    public async Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken)
    {
        PressStarted.TrySetResult();
        if (Gate is { } gate)
        {
            await gate.Task;
        }

        if (Unreachable)
        {
            return new ResultProblem("no answer");
        }

        lock (_lock)
        {
            _presses.Add(input);
            _pressed.Add(kvmSwitch);
        }

        if (TakesPresses)
        {
            ActiveInput = input;
            if (ReportsState)
            {
                Events.Writer.TryWrite(new KvmStateChanged(State));
            }
        }

        return Result.Success();
    }

    public async IAsyncEnumerable<DriverEvent> StreamEventsAsync(
        KvmSwitch kvmSwitch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Unreachable)
        {
            yield break;
        }

        if (ReportsState)
        {
            yield return new KvmStateChanged(State);
        }

        await foreach (var driverEvent in Events.Reader.ReadAllAsync(cancellationToken))
        {
            yield return driverEvent;
        }
    }
}
