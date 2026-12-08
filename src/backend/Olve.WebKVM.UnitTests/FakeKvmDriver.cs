using Olve.Results;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests;

/// <summary>
/// A driver a test steers: its power, whether the XIAO answers, whether a press takes effect, and a gate
/// a press waits on. <see cref="PressStarted"/> completes when a press reaches the driver.
/// </summary>
public sealed class FakeKvmDriver : IKvmDriver
{
    private readonly Lock _lock = new();
    private readonly List<int> _presses = [];

    public KvmPower Power { get; set; } = KvmPower.On;

    public int ActiveInput { get; set; } = 1;

    public bool Unreachable { get; set; }

    /// <summary>Whether a press changes the input the switch reads back.</summary>
    public bool TakesPresses { get; set; } = true;

    /// <summary>When set, a press waits for it to complete.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public TaskCompletionSource PressStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

    public Task<Result<KvmState>> ReadStateAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken) =>
        Task.FromResult(Unreachable
            ? Result.Failure<KvmState>([new ResultProblem("no answer")])
            : Result.Success(new KvmState(Power, Power == KvmPower.On ? ActiveInput : null)));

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
        }

        if (TakesPresses)
        {
            ActiveInput = input;
        }

        return Result.Success();
    }

    public IAsyncEnumerable<KvmEvent> StreamEventsAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken) =>
        AsyncEnumerable.Empty<KvmEvent>();
}
