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
    private static readonly KvmSwitch Kvm = TestSwitches.Kvm();

    private readonly EntityStore<KvmSwitch> _switches = new([Kvm]);
    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly Channel<SwitchObservation?> _observed = Channel.CreateUnbounded<SwitchObservation?>();
    private readonly FakeTimeProvider _time = new();
    private readonly SwitchReconnects _reconnects = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
    private readonly CancellationTokenSource _stop = new();

    public SwitchMonitorTests()
    {
        _observations.OnAdded.Subscribe(e => _observed.Writer.TryWrite(e.Entity));
        _observations.OnUpdated.Subscribe(e => _observed.Writer.TryWrite(e.After));
        _observations.OnDeleted.Subscribe(_ => _observed.Writer.TryWrite(null));
    }

    public void Dispose()
    {
        _timeout.Dispose();
        _stop.Dispose();
    }

    private SwitchMonitor Monitor(IKvmDriver driver, TimeProvider? time = null) =>
        TestSwitches.Monitor(_switches, new SwitchObservations(_observations), driver, _reconnects, time ?? _time);

    private Task Follow(IKvmDriver driver) => Monitor(driver).FollowAsync(Kvm, _stop.Token);

    private ValueTask<SwitchObservation?> Next() => _observed.Reader.ReadAsync(_timeout.Token);

    private static SwitchObservation On(KvmSwitch kvmSwitch, int input) => new(kvmSwitch.Id, true, new KvmState(KvmPower.On, input));

    [Test]
    public async Task Follow_ObservesTheCurrentState_ThenEachChange_ThenUnavailableWhenTheStreamEnds()
    {
        var driver = new FakeKvmDriver { ActiveInput = 2 };
        var following = Follow(driver);

        await Assert.That(await Next()).IsEqualTo(On(Kvm, 2));
        driver.Events.Writer.TryWrite(new KvmStateChanged(new KvmState(KvmPower.Off, null)));
        await Assert.That(await Next()).IsEqualTo(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.Off, null)));
        driver.Events.Writer.TryWrite(new KvmLogLine(KvmLogSource.Serial, "not a state"));
        driver.Events.Writer.Complete();
        await Assert.That(await Next()).IsEqualTo(SwitchObservation.Unavailable(Kvm.Id));

        await _stop.CancelAsync();
        await following;
    }

    [Test]
    public async Task Follow_ConnectedWithoutAState_IsUnknown()
    {
        var driver = new FakeKvmDriver { ReportsState = false };
        var following = Follow(driver);
        driver.Events.Writer.TryWrite(new XiaoConnected());

        await Assert.That(await Next()).IsEqualTo(new SwitchObservation(Kvm.Id, true, null));

        await _stop.CancelAsync();
        await following;
    }

    [Test]
    public async Task Follow_SwitchThatDoesNotReportItsState_IsConnectedWithoutAState_WhateverItsXiaoSends()
    {
        var stateless = Kvm with { ReadsState = false };
        _switches.Set(stateless);
        var driver = new FakeKvmDriver { ActiveInput = 3 };
        var following = Monitor(driver).FollowAsync(stateless, _stop.Token);

        await Assert.That(await Next()).IsEqualTo(new SwitchObservation(Kvm.Id, true, null));
        driver.Events.Writer.TryWrite(new KvmStateChanged(new KvmState(KvmPower.On, 4)));
        driver.Events.Writer.Complete();
        await Assert.That(await Next()).IsEqualTo(SwitchObservation.Unavailable(Kvm.Id));

        await _stop.CancelAsync();
        await following;
    }

    [Test]
    public async Task Follow_StreamEnded_ReconnectsAfterTheDelay()
    {
        var driver = new FakeKvmDriver { Unreachable = true };
        var ended = _time.GetUtcNow();
        var following = Follow(driver);
        await Assert.That(await Next()).IsEqualTo(SwitchObservation.Unavailable(Kvm.Id));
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

        await Assert.That(await next).IsEqualTo(On(Kvm, 3));
        await Assert.That(_reconnects.DueAt(Kvm.Id)).IsNull();
        await _stop.CancelAsync();
        await following;
    }

    [Test]
    public async Task Follow_EspHomeXiaoDown_IsUnavailable()
    {
        using var driver = new EspHomeKvmDriver(
            new EspHomeCredentials(FakeEspHome.Username, FakeEspHome.Password),
            new FakeEspHome { Down = true },
            _time,
            NullLogger<EspHomeKvmDriver>.Instance);
        var following = Follow(driver);

        await Assert.That(await Next()).IsEqualTo(SwitchObservation.Unavailable(Kvm.Id));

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
        var following = Monitor(driver, time).FollowAsync(Kvm, _stop.Token);
        var waits = new List<TimeSpan>();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var wait = await time.Delays.Reader.ReadAsync(_timeout.Token);
            waits.Add(wait);
            driver.Unreachable = attempt < 5;
            time.Advance(wait);
        }

        while (await Next() is not { Connected: true })
        {
        }

        driver.Events.Writer.Complete();
        var afterReporting = await time.Delays.Reader.ReadAsync(_timeout.Token);

        await Assert.That(waits.Select(w => w.TotalSeconds)).IsEquivalentTo([5d, 10d, 20d, 30d, 30d], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(afterReporting).IsEqualTo(SwitchMonitor.ReconnectDelay);
        await _stop.CancelAsync();
        await following;
    }

    [Test]
    public async Task Startup_FollowsEverySwitch_AndOneAddedLater_StopsFollowingOneRemoved()
    {
        var driver = new InMemoryKvmDriver();
        using var monitor = Monitor(driver);
        await monitor.OnStartupAsync(CancellationToken.None);
        await Assert.That(await Next()).IsEqualTo(On(Kvm, 1));

        var added = TestSwitches.Kvm("kvm-2");
        _switches.Set(added);
        await Assert.That(await Next()).IsEqualTo(On(added, 1));

        _ = _switches.Delete(added.Id);
        await Assert.That(await Next()).IsNull();
        _ = await driver.SetInputAsync(added, 3, CancellationToken.None);
        _ = await driver.SetInputAsync(Kvm, 2, CancellationToken.None);

        await Assert.That(await Next()).IsEqualTo(On(Kvm, 2));
        await Assert.That(_observations.Contains(added.Id)).IsFalse();
    }

    [Test]
    public async Task Startup_NewAddress_IsUnavailable_ThenFollowedAgain_ANewNameIsNot()
    {
        var driver = new InMemoryKvmDriver();
        using var monitor = Monitor(driver);
        await monitor.OnStartupAsync(CancellationToken.None);
        await Assert.That(await Next()).IsEqualTo(On(Kvm, 1));

        _switches.Set(Kvm with { Name = "Renamed" });
        _ = await driver.SetInputAsync(Kvm, 2, CancellationToken.None);
        await Assert.That(await Next()).IsEqualTo(On(Kvm, 2));

        _switches.Set(Kvm with { Connection = new EspHomeConnection(new Uri("http://kvm-1b.invalid")) });
        await Assert.That(await Next()).IsEqualTo(SwitchObservation.Unavailable(Kvm.Id));
        await Assert.That(await Next()).IsEqualTo(On(Kvm, 2));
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
