using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Keeps each switch's <see cref="SwitchObservation"/>: follows its driver's event stream, connected from its first
/// event (the current state, then each change), and marks the switch unavailable when the stream ends. Follows every
/// switch in the store: one added from now on, one whose address or <c>readsState</c> changes again from unavailable,
/// and none once removed. It is the one place that reconnects: after <see cref="ReconnectDelay"/>, doubled for each
/// further attempt that brings nothing, up to <see cref="MaxReconnectDelay"/> (<see cref="SwitchReconnects"/> says
/// when). The only writer of observations, through <see cref="SwitchObservations"/>, so a switch's observations change
/// in the order its XIAO reported them; a follow that was stopped writes nothing more. Each log line goes to
/// <see cref="SwitchLogs"/>; a new serial line, not a replay, updates the switch's signals (<see cref="SignalParser"/>),
/// which are unknown again after a connect and whenever the switch is off or starting.
/// </summary>
public sealed class SwitchMonitor(
    EntityStore<KvmSwitch> switches,
    SwitchObservations observations,
    SwitchLogs logs,
    IKvmDriver driver,
    SwitchReconnects reconnects,
    KvmSettings settings,
    TimeProvider time,
    ILogger<SwitchMonitor> logger) : IAsyncOnStartup, IDisposable
{
    /// <summary>The wait after a stream that brought something ends, and before the first retry.</summary>
    public static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between attempts, so a XIAO that comes back shows within it.</summary>
    public static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _stopping = new();

    // Every write a follow makes happens under it, after checking the follow wasn't stopped; stopping one happens
    // under it too.
    private readonly Lock _lock = new();
    private readonly Dictionary<Id<KvmSwitch>, CancellationTokenSource> _following = [];

    /// <summary>After the event registration (1), so every observation is broadcast.</summary>
    public int Priority => 2;

    public Task OnStartupAsync(CancellationToken cancellationToken)
    {
        switches.OnAdded.Subscribe(e => Start(e.Entity));
        switches.OnUpdated.Subscribe(e => Changed(e.Before, e.After));
        switches.OnDeleted.Subscribe(e => Stop(e.Id));
        var stored = switches.List();
        foreach (var kvmSwitch in stored)
        {
            Start(kvmSwitch);
        }

        logger.LogInformation(
            "ESPHome switches through the {Driver} driver, device switches through the device link; {Count} switches: {Keys}",
            settings.Driver,
            stored.Count,
            string.Join(", ", stored.Select(s => s.Key).Order(StringComparer.Ordinal)));
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    /// <summary>The wait after <paramref name="failures"/> attempts in a row that brought nothing (0 after one that did).</summary>
    public static TimeSpan DelayAfter(int failures)
    {
        var delay = ReconnectDelay;
        for (var i = 1; i < failures && delay < MaxReconnectDelay; i++)
        {
            delay *= 2;
        }

        return delay < MaxReconnectDelay ? delay : MaxReconnectDelay;
    }

    /// <summary>
    /// Follows one switch until <paramref name="cancellationToken"/> is cancelled, with its latest configuration from
    /// the store on each connect.
    /// </summary>
    public async Task FollowAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            var current = switches.TryGet(kvmSwitch.Id, out var stored) && stored is not null ? stored : kvmSwitch;
            if (!Write(cancellationToken, () => reconnects.Clear(current.Id)))
            {
                return;
            }

            var reported = false;
            KvmState? state = null;
            var signals = SwitchSignals.Unknown;
            try
            {
                await foreach (var report in driver.StreamEventsAsync(current, cancellationToken))
                {
                    if (!reported && failures > 0)
                    {
                        logger.LogInformation("Switch {Key} answers again after {Failures} failed attempts.", current.Key, failures);
                    }

                    // Connected from the first event. A switch that doesn't report its state reads unknown, whatever its
                    // XIAO sends.
                    var next = report is KvmStateChanged changed && current.ReadsState ? changed.State : state;
                    var nextSignals = report is KvmStateChanged { State.Power: not KvmPower.On } ? SwitchSignals.Unknown : signals;
                    if (report is KvmLogLine line)
                    {
                        SwitchLogEntry? kept = null;
                        _ = Write(cancellationToken, () => kept = logs.Append(current.Id, line));
                        if (kept is not null && line is { Source: KvmLogSource.Serial, Replay: false })
                        {
                            nextSignals = SignalParser.Apply(nextSignals, line.Text, next is { Power: KvmPower.On } on ? on.ActiveInput : null);
                        }
                    }

                    if (!reported || next != state || nextSignals != signals)
                    {
                        state = next;
                        signals = nextSignals;
                        var observation = new SwitchObservation(current.Id, true, next) { Signals = nextSignals };
                        _ = Write(cancellationToken, () => observations.Set(observation));
                    }

                    reported = true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // Once per outage at Warning; the retries after it at Debug.
                logger.Log(
                    reported || failures == 0 ? LogLevel.Warning : LogLevel.Debug,
                    exception,
                    "The event stream of switch {Key} failed.",
                    current.Key);
            }

            if (reported && !cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("Switch {Key} stopped reporting; it reads unavailable until its XIAO reconnects.", current.Key);
            }

            failures = reported ? 0 : failures + 1;
            var delay = DelayAfter(failures);

            // Scheduled before the switch reads unavailable, so a 503 for it always knows when to retry.
            var stillFollowing = Write(cancellationToken, () =>
            {
                reconnects.Schedule(current.Id, time.GetUtcNow() + delay);
                observations.Set(SwitchObservation.Unavailable(current.Id));
            });
            if (!stillFollowing)
            {
                return;
            }

            try
            {
                await Task.Delay(delay, time, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // Runs the write unless the follow was stopped; false once it was.
    private bool Write(CancellationToken following, Action write)
    {
        lock (_lock)
        {
            if (following.IsCancellationRequested)
            {
                return false;
            }

            write();
            return true;
        }
    }

    private void Start(KvmSwitch kvmSwitch)
    {
        lock (_lock)
        {
            if (!_following.ContainsKey(kvmSwitch.Id))
            {
                Begin(kvmSwitch);
            }
        }
    }

    // A new address or readsState: the old follow stops writing, the switch reads unavailable, and a new follow starts.
    private void Changed(KvmSwitch before, KvmSwitch after)
    {
        if (before.SameLink(after))
        {
            return;
        }

        lock (_lock)
        {
            End(after.Id);
            observations.Set(SwitchObservation.Unavailable(after.Id));
            Begin(after);
        }
    }

    private void Stop(Id<KvmSwitch> switchId)
    {
        lock (_lock)
        {
            End(switchId);
            observations.Forget(switchId);
        }
    }

    // Under _lock.
    private void Begin(KvmSwitch kvmSwitch)
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        var follow = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        _following[kvmSwitch.Id] = follow;
        _ = Task.Run(() => FollowAsync(kvmSwitch, follow.Token), CancellationToken.None);
    }

    // Under _lock.
    private void End(Id<KvmSwitch> switchId)
    {
        if (_following.Remove(switchId, out var follow))
        {
            follow.Cancel();
            follow.Dispose();
        }

        reconnects.Clear(switchId);
    }
}
