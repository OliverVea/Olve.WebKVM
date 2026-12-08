using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Requests;

/// <summary>
/// Presses switch requests, one at a time per switch. An accepted request waits in memory for its switch;
/// a newer one supersedes the one waiting (latest wins), and one not pressed within
/// <see cref="PendingExpiry"/> fails instead, so a press never fires late. Each press goes to the switch as it is
/// configured then. For a switch that reports its state, a press is done once the observed state
/// (<see cref="SwitchObservations"/>) shows the input, so its <c>switch.state</c> goes out before the request's
/// <c>done</c>; failed if it doesn't within <see cref="ConfirmTimeout"/>. A request for the input such a switch
/// already shows, with nothing pressing or waiting for it, is done at once and never pressed. For a switch that
/// doesn't report its state, a press is done once its XIAO took it. A removed switch's waiting and pressing requests
/// fail. Finished requests stay for <see cref="Retention"/>.
/// </summary>
public sealed class SwitchRequestQueue(
    EntityStore<SwitchRequest> store,
    EntityStore<KvmSwitch> switches,
    IKvmDriver driver,
    SwitchObservations observations,
    TimeProvider time) : IDisposable
{
    public static readonly TimeSpan PendingExpiry = TimeSpan.FromSeconds(10);

    // JP1's SW line strobes low for 1.0 s per change; the XIAO reports the new input after that.
    public static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);

    private readonly Lock _lock = new();
    private readonly Dictionary<Id<KvmSwitch>, Id<SwitchRequest>> _waiting = [];
    private readonly Dictionary<Id<KvmSwitch>, Pump> _pumps = [];
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Accepts a request for the switch; it supersedes the one waiting, if any. With nothing pressing or waiting
    /// for a switch that reports its state, and its observed state already on <paramref name="input"/>, nothing is
    /// pressed: the request goes from pending to done here, never pressing.
    /// </summary>
    public SwitchRequest Accept(KvmSwitch kvmSwitch, int input)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            Sweep(now);
            var request = new SwitchRequest(Id.New<SwitchRequest>(), kvmSwitch.Id, input, SwitchRequestStatus.Pending, null, now, now);
            if (IsIdleOn(kvmSwitch, input))
            {
                store.Set(request);
                return Change(request.Id, SwitchRequestStatus.Done, null, now);
            }

            if (_waiting.Remove(kvmSwitch.Id, out var waiting))
            {
                Change(waiting, SwitchRequestStatus.Superseded, null, now);
            }

            store.Set(request);
            _waiting[kvmSwitch.Id] = request.Id;
            if (!_pumps.ContainsKey(kvmSwitch.Id))
            {
                var removed = new CancellationTokenSource();
                _pumps[kvmSwitch.Id] = new Pump(Task.Run(() => PumpAsync(kvmSwitch.Id, removed.Token)), removed);
            }

            return request;
        }
    }

    /// <summary>
    /// Ends the requests of a switch being removed: the one waiting and the one pressing fail, tagged
    /// <c>switch-removed</c>. A press already sent can't be taken back.
    /// </summary>
    public void Remove(KvmSwitch kvmSwitch)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            _waiting.Remove(kvmSwitch.Id);
            var open = store.List()
                .Where(r => r.SwitchId == kvmSwitch.Id && r.Status is SwitchRequestStatus.Pending or SwitchRequestStatus.Pressing)
                .OrderBy(r => r.CreatedAt)
                .ToList();
            foreach (var request in open)
            {
                Change(request.Id, SwitchRequestStatus.Failed, new ResultProblem("Switch '{0}' was removed.", kvmSwitch.Key)
                {
                    Tags = ["switch-removed"],
                }, now);
            }

            if (_pumps.TryGetValue(kvmSwitch.Id, out var pump))
            {
                pump.Removed.Cancel();
            }
        }
    }

    /// <summary>The request, or null once it is unknown or past <see cref="Retention"/>.</summary>
    public SwitchRequest? Find(Id<SwitchRequest> id)
    {
        lock (_lock)
        {
            Sweep(time.GetUtcNow());
            return store.TryGet(id, out var request) ? request : null;
        }
    }

    /// <summary>Completes once the switch has nothing left to press.</summary>
    public Task IdleAsync(Id<KvmSwitch> switchId)
    {
        lock (_lock)
        {
            return _pumps.GetValueOrDefault(switchId)?.Task ?? Task.CompletedTask;
        }
    }

    public void Dispose() => _stopping.Cancel();

    private async Task PumpAsync(Id<KvmSwitch> switchId, CancellationToken removed)
    {
        while (true)
        {
            SwitchRequest request;
            KvmSwitch kvmSwitch;
            lock (_lock)
            {
                var now = time.GetUtcNow();
                Sweep(now);
                if (_stopping.IsCancellationRequested || removed.IsCancellationRequested
                    || !switches.TryGet(switchId, out var current) || current is null
                    || !_waiting.Remove(switchId, out var next))
                {
                    if (_pumps.Remove(switchId, out var pump))
                    {
                        pump.Removed.Dispose();
                    }

                    return;
                }

                kvmSwitch = current;
                request = Change(next, SwitchRequestStatus.Pressing, null, now);
            }

            Result outcome;
            try
            {
                outcome = await PressAsync(kvmSwitch, request.Input, removed);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                outcome = new ResultProblem("The service stopped before switch '{0}' confirmed input {1}.", kvmSwitch.Key, request.Input);
            }
            catch (OperationCanceledException) when (removed.IsCancellationRequested)
            {
                // Remove has failed it already.
                outcome = Result.Success();
            }
            catch (Exception exception)
            {
                outcome = new ResultProblem(exception, "Pressing switch '{0}' failed.", kvmSwitch.Key);
            }

            lock (_lock)
            {
                // Still pressing unless the switch was removed meanwhile.
                if (store.TryGet(request.Id, out var current) && current?.Status == SwitchRequestStatus.Pressing)
                {
                    if (outcome.TryPickProblems(out var problems))
                    {
                        Change(request.Id, SwitchRequestStatus.Failed, problems.First(), time.GetUtcNow());
                    }
                    else
                    {
                        Change(request.Id, SwitchRequestStatus.Done, null, time.GetUtcNow());
                    }
                }
            }
        }
    }

    private async Task<Result> PressAsync(KvmSwitch kvmSwitch, int input, CancellationToken removed)
    {
        using var timeout = new CancellationTokenSource(ConfirmTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _stopping.Token, removed);
        var pressed = false;
        try
        {
            if ((await driver.SetInputAsync(kvmSwitch, input, linked.Token)).TryPickProblems(out var problems))
            {
                return NotTaken(kvmSwitch, string.Join(" ", problems.Select(p => p.FormattedMessage)));
            }

            // A switch that doesn't report its state can't show the input: the XIAO taking the press is all there is.
            if (!kvmSwitch.ReadsState)
            {
                return Result.Success();
            }

            pressed = true;
            await observations.WaitUntilAsync(
                kvmSwitch.Id,
                state => state is { Power: KvmPower.On } && state.ActiveInput == input,
                linked.Token);
            return Result.Success();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !_stopping.IsCancellationRequested && !removed.IsCancellationRequested)
        {
            return pressed
                ? new ResultProblem("Switch '{0}' did not confirm input {1} within {2} s.", kvmSwitch.Key, input, ConfirmTimeout.TotalSeconds)
                {
                    Tags = ["kvm-unconfirmed"],
                    IsRetryable = true,
                }
                : Unreachable(kvmSwitch, $"no answer within {ConfirmTimeout.TotalSeconds} s.");
        }
    }

    private static ResultProblem NotTaken(KvmSwitch kvmSwitch, string detail) =>
        new("The XIAO of switch '{0}' did not take the press: {1}", kvmSwitch.Key, detail)
        {
            Tags = ["xiao-unreachable"],
            IsRetryable = true,
        };

    private static ResultProblem Unreachable(KvmSwitch kvmSwitch, string detail) =>
        new("The XIAO of switch '{0}' did not answer: {1}", kvmSwitch.Key, detail)
        {
            Tags = ["xiao-unreachable"],
            IsRetryable = true,
        };

    // The switch reports its state, no request of it is pending or pressing, and its state, as already broadcast,
    // shows the input. Under _lock, after Sweep.
    private bool IsIdleOn(KvmSwitch kvmSwitch, int input) =>
        kvmSwitch.ReadsState
        && !store.List().Any(r => r.SwitchId == kvmSwitch.Id && r.Status is SwitchRequestStatus.Pending or SwitchRequestStatus.Pressing)
        && observations.Latest(kvmSwitch.Id) is { Power: KvmPower.On } state
        && state.ActiveInput == input;

    // Fails a waiting request past PendingExpiry and forgets finished ones past Retention. Under _lock.
    private void Sweep(DateTimeOffset now)
    {
        foreach (var (switchId, id) in _waiting.ToList())
        {
            if (store.TryGet(id, out var waiting) && waiting is not null && now - waiting.CreatedAt > PendingExpiry)
            {
                _waiting.Remove(switchId);
                Change(id, SwitchRequestStatus.Failed, new ResultProblem("Not pressed within {0} s of being accepted, so it never will be.", PendingExpiry.TotalSeconds)
                {
                    Tags = ["expired"],
                    IsRetryable = true,
                }, now);
            }
        }

        foreach (var finished in store.List().Where(r => r.IsFinished && now - r.UpdatedAt > Retention).ToList())
        {
            _ = store.Delete(finished.Id);
        }
    }

    // Under _lock.
    private SwitchRequest Change(Id<SwitchRequest> id, SwitchRequestStatus status, ResultProblem? problem, DateTimeOffset now)
    {
        store.TryGet(id, out var request);
        var changed = request! with { Status = status, Problem = problem, UpdatedAt = now };
        store.Set(changed);
        return changed;
    }

    private sealed record Pump(Task Task, CancellationTokenSource Removed);
}
