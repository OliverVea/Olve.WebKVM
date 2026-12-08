namespace Olve.WebKVM.Devices;

/// <summary>
/// Failed setup codes at the device link's upgrade, counted service-wide: at most <see cref="Limit"/> in
/// <see cref="Window"/>. LAN clients all reach the service SNATed by klipper-lb, so a per-address limit couldn't tell
/// them apart. While the limit holds, a setup code is refused without being checked.
/// </summary>
public sealed class SetupAttempts(TimeProvider time)
{
    public const int Limit = 10;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Queue<DateTimeOffset> _failures = new();

    /// <summary>Whether <see cref="Limit"/> codes failed within the last <see cref="Window"/>.</summary>
    public bool IsLimited
    {
        get
        {
            lock (_lock)
            {
                Forget(time.GetUtcNow());
                return _failures.Count >= Limit;
            }
        }
    }

    public void Fail()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            Forget(now);
            _failures.Enqueue(now);
        }
    }

    // Under _lock.
    private void Forget(DateTimeOffset now)
    {
        while (_failures.TryPeek(out var at) && now - at >= Window)
        {
            _failures.Dequeue();
        }
    }
}
