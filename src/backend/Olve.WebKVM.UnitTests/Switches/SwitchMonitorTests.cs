using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;
using Olve.WebKVM.UnitTests.Drivers;

namespace Olve.WebKVM.UnitTests.Switches;

public sealed class SwitchMonitorTests : IDisposable
{
    private static readonly KvmSwitch Kvm = new(Id.New<KvmSwitch>(), "kvm-1", "HDMI KVM 1", 4);

    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly Channel<KvmState?> _observed = Channel.CreateUnbounded<KvmState?>();
    private readonly FakeTimeProvider _time = new();
    private readonly SwitchReconnects _reconnects = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
    private readonly CancellationTokenSource _stop = new();

    public SwitchMonitorTests()
    {
        _observations.OnAdded.Subscribe(e => _observed.Writer.TryWrite(e.Entity.State));
        _observations.OnUpdated.Subscribe(e => _observed.Writer.TryWrite(e.After.State));
    }

    public void Dispose()
    {
        _timeout.Dispose();
        _stop.Dispose();
    }

    private Task Follow(IKvmDriver driver) =>
        new SwitchMonitor(new EntityStore<KvmSwitch>([Kvm]), new SwitchObservations(_observations), driver, _reconnects, _time, NullLogger<SwitchMonitor>.Instance)
            .FollowAsync(Kvm, _stop.Token);

    private ValueTask<KvmState?> Next() => _observed.Reader.ReadAsync(_timeout.Token);

    [Test]
    public async Task Follow_ObservesTheCurrentState_ThenEachChange_ThenUnknownWhenTheStreamEnds()
    {
        var driver = new FakeKvmDriver { ActiveInput = 2 };
        var following = Follow(driver);

        await Assert.That(await Next()).IsEqualTo(new KvmState(KvmPower.On, 2));
        driver.Events.Writer.TryWrite(new KvmStateChanged(new KvmState(KvmPower.Off, null)));
        await Assert.That(await Next()).IsEqualTo(new KvmState(KvmPower.Off, null));
        driver.Events.Writer.TryWrite(new KvmLogLine(KvmLogSource.Serial, "not a state"));
        driver.Events.Writer.Complete();
        await Assert.That(await Next()).IsNull();

        await _stop.CancelAsync();
        await following;
    }

    [Test]
    public async Task Follow_StreamEnded_ReconnectsAfterTheDelay()
    {
        var driver = new FakeKvmDriver { Unreachable = true };
        var ended = _time.GetUtcNow();
        var following = Follow(driver);
        await Assert.That(await Next()).IsNull();
        await Assert.That(_reconnects.DueAt(Kvm.Id)).IsEqualTo(ended + SwitchMonitor.ReconnectDelay);

        driver.Unreachable = false;
        driver.ActiveInput = 3;
        var next = Next().AsTask();
        while (!next.IsCompleted)
        {
            // The delay may start after an advance; advancing again until the reconnect shows is harmless.
            _time.Advance(SwitchMonitor.ReconnectDelay);
            await Task.WhenAny(next, Task.Delay(20, _timeout.Token));
        }

        await Assert.That(await next).IsEqualTo(new KvmState(KvmPower.On, 3));
        await Assert.That(_reconnects.DueAt(Kvm.Id)).IsNull();
        await _stop.CancelAsync();
        await following;
    }

    [Test]
    public async Task Follow_EspHomeXiaoDown_IsUnknown()
    {
        using var driver = new EspHomeKvmDriver(
            new KvmSettings(
                KvmDriverKind.EspHome,
                [new KvmSwitchConfig("kvm-1", "HDMI KVM 1", 4, new Uri("http://kvm-1.invalid"))],
                new EspHomeCredentials(FakeEspHome.Username, FakeEspHome.Password)),
            new FakeEspHome { Down = true },
            _time,
            NullLogger<EspHomeKvmDriver>.Instance);
        var following = Follow(driver);

        await Assert.That(await Next()).IsNull();

        await _stop.CancelAsync();
        await following;
    }

    [Test]
    [Arguments(0, 5)]
    [Arguments(1, 5)]
    [Arguments(2, 10)]
    [Arguments(3, 20)]
    [Arguments(4, 30)]
    [Arguments(9, 30)]
    public async Task DelayAfter_DoublesForEachFailedAttempt_UpTo30s(int failures, int seconds) =>
        await Assert.That(SwitchMonitor.DelayAfter(failures)).IsEqualTo(TimeSpan.FromSeconds(seconds));

    [Test]
    public async Task Follow_FailingAgain_BacksOff_ThenStartsOverOnceTheSwitchReports()
    {
        var time = new WatchedTime();
        var driver = new FakeKvmDriver { Unreachable = true };
        var following = new SwitchMonitor(new EntityStore<KvmSwitch>([Kvm]), new SwitchObservations(_observations), driver, _reconnects, time, NullLogger<SwitchMonitor>.Instance)
            .FollowAsync(Kvm, _stop.Token);
        var waits = new List<TimeSpan>();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var wait = await time.Delays.Reader.ReadAsync(_timeout.Token);
            waits.Add(wait);
            driver.Unreachable = attempt < 5;
            time.Advance(wait);
        }

        while (await Next() is null)
        {
        }

        driver.Events.Writer.Complete();
        var afterReporting = await time.Delays.Reader.ReadAsync(_timeout.Token);

        await Assert.That(waits.Select(w => w.TotalSeconds)).IsEquivalentTo([5d, 10d, 20d, 30d, 30d], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(afterReporting).IsEqualTo(SwitchMonitor.ReconnectDelay);
        await _stop.CancelAsync();
        await following;
    }

    // A fake clock that says each wait started on it (the monitor's only timers are its reconnect delays).
    private sealed class WatchedTime : FakeTimeProvider
    {
        public Channel<TimeSpan> Delays { get; } = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Delays.Writer.TryWrite(dueTime);
            return timer;
        }
    }
}
