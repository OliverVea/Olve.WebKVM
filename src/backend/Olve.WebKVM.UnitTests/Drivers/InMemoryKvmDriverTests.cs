using Microsoft.Extensions.Time.Testing;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Drivers;

public sealed class InMemoryKvmDriverTests : IDisposable
{
    private static readonly KvmSwitch Kvm = TestSwitches.Kvm();

    private readonly FakeTimeProvider _time = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));

    public void Dispose() => _timeout.Dispose();

    // The events up to and including the first that matches.
    private async Task<List<DriverEvent>> ReadUntil(IAsyncEnumerator<DriverEvent> events, Func<DriverEvent, bool> last)
    {
        List<DriverEvent> read = [];
        while (await events.MoveNextAsync())
        {
            read.Add(events.Current);
            if (last(events.Current))
            {
                return read;
            }
        }

        return read;
    }

    private static bool IsRouting(DriverEvent e) => e is KvmLogLine { Text: var text } && text.StartsWith("Routing Change", StringComparison.Ordinal);

    [Test]
    public async Task Plain_SendsItsStateOnly()
    {
        var driver = new InMemoryKvmDriver();
        await using var events = driver.StreamEventsAsync(Kvm, _timeout.Token).GetAsyncEnumerator(_timeout.Token);

        await Assert.That(await events.MoveNextAsync()).IsTrue();
        await Assert.That(events.Current).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.On, 1)));
        _ = await driver.SetInputAsync(Kvm, 3, _timeout.Token);
        await Assert.That(await events.MoveNextAsync()).IsTrue();
        await Assert.That(events.Current).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.On, 3)));
    }

    [Test]
    public async Task Simulating_SendsTheControllersBootLog_SourcesOnInputs1To3_NoVideoOn4_AndAMonitor()
    {
        var driver = InMemoryKvmDriver.Simulating(_time);
        await using var events = driver.StreamEventsAsync(Kvm, _timeout.Token).GetAsyncEnumerator(_timeout.Token);

        var read = await ReadUntil(events, IsRouting);

        await Assert.That(read[0]).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.On, 1)));
        var lines = read.OfType<KvmLogLine>().ToList();
        await Assert.That(lines.Select(l => l.Sequence)).IsEquivalentTo(lines.Select((_, i) => (long?)(i + 1)));
        var signals = lines.Select(l => l.Text).Aggregate(SwitchSignals.Unknown, SignalParser.Apply);
        await Assert.That((signals.Input1, signals.Input2, signals.Input3, signals.Input4, signals.Output))
            .IsEqualTo((InputSource.Receiving, InputSource.Receiving, InputSource.Receiving, InputSource.NoVideo, OutputSink.Transmitting));
    }

    [Test]
    public async Task Simulating_SendsTheSameNumberedLinesOnEachConnect()
    {
        var driver = InMemoryKvmDriver.Simulating(_time);
        await using var first = driver.StreamEventsAsync(Kvm, _timeout.Token).GetAsyncEnumerator(_timeout.Token);
        await using var second = driver.StreamEventsAsync(Kvm, _timeout.Token).GetAsyncEnumerator(_timeout.Token);

        var once = await ReadUntil(first, IsRouting);
        var again = await ReadUntil(second, IsRouting);

        await Assert.That(again).IsEquivalentTo(once);
    }

    [Test]
    public async Task Simulating_APressTakesThePressDelay_ThenLogsTheRoutingAndTheState()
    {
        var driver = InMemoryKvmDriver.Simulating(_time);
        await using var events = driver.StreamEventsAsync(Kvm, _timeout.Token).GetAsyncEnumerator(_timeout.Token);
        _ = await ReadUntil(events, IsRouting);

        // Input 1 then tells its signal; its last line is the timing line.
        _ = await ReadUntil(events, e => e is KvmLogLine { Text: var text } && text.StartsWith("118:", StringComparison.Ordinal));

        var pressing = driver.SetInputAsync(Kvm, 2, _timeout.Token);
        var pressed = await ReadUntil(events, e => e is KvmLogLine { Source: KvmLogSource.Xiao });
        await Assert.That(pressing.IsCompleted).IsFalse();
        _time.Advance(InMemoryKvmDriver.PressDelay);
        _ = await pressing;

        var after = await ReadUntil(events, e => e is KvmStateChanged);
        await Assert.That(pressed.Count).IsEqualTo(1);
        await Assert.That(((KvmLogLine)after[0]).Text).IsEqualTo("Routing Change Port2=>TxA");
        await Assert.That(after[^1]).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.On, 2)));
    }
}
