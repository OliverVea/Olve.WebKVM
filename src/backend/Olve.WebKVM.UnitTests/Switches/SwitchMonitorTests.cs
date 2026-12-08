using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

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
        driver.Events.Writer.TryWrite(new KvmLogLine("not a state"));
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
    public async Task Follow_EspHomeStub_IsUnknown()
    {
        var driver = new EspHomeKvmDriver(new KvmSettings(KvmDriverKind.EspHome, [new KvmSwitchConfig("kvm-1", "HDMI KVM 1", 4, new Uri("http://kvm-1.invalid"))]));
        var following = Follow(driver);

        await Assert.That(await Next()).IsNull();

        await _stop.CancelAsync();
        await following;
    }
}
