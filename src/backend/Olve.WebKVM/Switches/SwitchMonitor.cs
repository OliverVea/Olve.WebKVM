using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Keeps each switch's <see cref="SwitchObservation"/>: follows its driver's event stream (the current state
/// first, then each change) and marks the switch unknown when the stream ends, reconnecting after
/// <see cref="ReconnectDelay"/> (<see cref="SwitchReconnects"/> says when). The only writer of observations, so a switch's observations change in the
/// order its XIAO reported them.
/// </summary>
public sealed class SwitchMonitor(
    EntityStore<KvmSwitch> switches,
    EntityStore<SwitchObservation, Id<KvmSwitch>> observations,
    IKvmDriver driver,
    SwitchReconnects reconnects,
    TimeProvider time,
    ILogger<SwitchMonitor> logger) : IAsyncOnStartup, IDisposable
{
    public static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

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

    /// <summary>Follows one switch until <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task FollowAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken)
    {
        while (true)
        {
            reconnects.Clear(kvmSwitch.Id);
            try
            {
                await foreach (var report in driver.StreamEventsAsync(kvmSwitch, cancellationToken))
                {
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
                logger.LogWarning(exception, "The event stream of switch {Key} failed.", kvmSwitch.Key);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (observations.TryGet(kvmSwitch.Id, out var last) && last?.State is not null)
            {
                logger.LogInformation("Switch {Key} stopped reporting; it reads unknown until its XIAO reconnects.", kvmSwitch.Key);
            }

            // Scheduled before the switch reads unknown, so a 503 for it always knows when to retry.
            reconnects.Schedule(kvmSwitch.Id, time.GetUtcNow() + ReconnectDelay);
            observations.Set(new SwitchObservation(kvmSwitch.Id, null));
            try
            {
                await Task.Delay(ReconnectDelay, time, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
