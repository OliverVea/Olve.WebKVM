using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Keeps each switch's <see cref="SwitchObservation"/>: follows its driver's event stream (the current state
/// first, then each change) and marks the switch unknown when the stream ends. It is the one place that reconnects:
/// after <see cref="ReconnectDelay"/>, doubled for each further attempt that brings nothing, up to
/// <see cref="MaxReconnectDelay"/> (<see cref="SwitchReconnects"/> says when). The only writer of observations,
/// through <see cref="SwitchObservations"/>, so a switch's observations change in the order its XIAO reported
/// them.
/// </summary>
public sealed class SwitchMonitor(
    EntityStore<KvmSwitch> switches,
    SwitchObservations observations,
    IKvmDriver driver,
    SwitchReconnects reconnects,
    TimeProvider time,
    ILogger<SwitchMonitor> logger) : IAsyncOnStartup, IDisposable
{
    /// <summary>The wait after a stream that brought something ends, and before the first retry.</summary>
    public static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between attempts, so a XIAO that comes back shows within it.</summary>
    public static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _stopping = new();

    /// <summary>After the seeder (0) and the event registration (1), so every observation is broadcast.</summary>
    public int Priority => 2;

    public Task OnStartupAsync(CancellationToken cancellationToken)
    {
        foreach (var kvmSwitch in switches.List())
        {
            _ = Task.Run(() => FollowAsync(kvmSwitch, _stopping.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public void Dispose() => _stopping.Cancel();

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

    /// <summary>Follows one switch until <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task FollowAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            reconnects.Clear(kvmSwitch.Id);
            var reported = false;
            try
            {
                await foreach (var report in driver.StreamEventsAsync(kvmSwitch, cancellationToken))
                {
                    if (!reported && failures > 0)
                    {
                        logger.LogInformation("Switch {Key} answers again after {Failures} failed attempts.", kvmSwitch.Key, failures);
                    }

                    reported = true;
                    if (report is KvmStateChanged changed)
                    {
                        observations.Set(new SwitchObservation(kvmSwitch.Id, changed.State));
                    }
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
                    kvmSwitch.Key);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (observations.Latest(kvmSwitch.Id) is not null)
            {
                logger.LogInformation("Switch {Key} stopped reporting; it reads unknown until its XIAO reconnects.", kvmSwitch.Key);
            }

            failures = reported ? 0 : failures + 1;
            var delay = DelayAfter(failures);

            // Scheduled before the switch reads unknown, so a 503 for it always knows when to retry.
            reconnects.Schedule(kvmSwitch.Id, time.GetUtcNow() + delay);
            observations.Set(new SwitchObservation(kvmSwitch.Id, null));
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
}
