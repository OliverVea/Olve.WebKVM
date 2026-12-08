using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Olve.TypeSpec;
using Olve.WebKVM.Streaming;

namespace Olve.WebKVM.UnitTests.Streaming;

public class ChangeBroadcasterTests
{
    private static ChangeBroadcaster New(TimeProvider? time = null) => new(time ?? new FakeTimeProvider(), NullLogger<ChangeBroadcaster>.Instance);

    private static Contract.KvmEvent Change() => new Contract.StreamResync { Reason = "test" };

    private static List<ServerSentEvent<Contract.KvmEvent>> Drain(ChangeSubscription subscription)
    {
        var items = new List<ServerSentEvent<Contract.KvmEvent>>();
        while (subscription.Reader.TryRead(out var item))
        {
            items.Add(item);
        }

        return items;
    }

    [Test]
    public async Task Publish_FansOutToEverySubscriber_WithEpochSeqIds()
    {
        var broadcaster = New();
        using var first = broadcaster.Subscribe(null);
        using var second = broadcaster.Subscribe(null);

        broadcaster.Publish(Change());
        broadcaster.Publish(Change());

        await Assert.That(Drain(first).Select(i => i.Id ?? string.Empty)).IsEquivalentTo(
            [$"{broadcaster.Epoch}-1", $"{broadcaster.Epoch}-2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Drain(second).Count).IsEqualTo(2);
    }

    [Test]
    public async Task SlowClient_IsDisconnected_OthersKeepReceiving()
    {
        var broadcaster = New();
        using var slow = broadcaster.Subscribe(null);
        using var fast = broadcaster.Subscribe(null);

        for (var i = 0; i < ChangeBroadcaster.ClientCapacity; i++)
        {
            broadcaster.Publish(Change());
            Drain(fast);
        }

        broadcaster.Publish(Change());

        await Assert.That(Drain(fast).Count).IsEqualTo(1);
        await Assert.That(Drain(slow).Count).IsEqualTo(ChangeBroadcaster.ClientCapacity);
        await Assert.That(slow.Reader.Completion.IsCompleted).IsTrue();
    }

    [Test]
    public async Task Dispose_Unsubscribes()
    {
        var broadcaster = New();
        var subscription = broadcaster.Subscribe(null);
        await Assert.That(broadcaster.SubscriberCount).IsEqualTo(1);

        subscription.Dispose();

        await Assert.That(broadcaster.SubscriberCount).IsEqualTo(0);
    }

    [Test]
    public async Task CancellingTheStream_Unsubscribes()
    {
        var broadcaster = New();
        using var cts = new CancellationTokenSource();
        await using var stream = broadcaster.StreamAsync(null, cts.Token).GetAsyncEnumerator(cts.Token);

        await Assert.That(await stream.MoveNextAsync()).IsTrue();
        await Assert.That(stream.Current.Data.EventType).IsEqualTo("hello");
        await Assert.That(broadcaster.SubscriberCount).IsEqualTo(1);

        var next = stream.MoveNextAsync();
        await cts.CancelAsync();

        await Assert.That(await next).IsFalse();
        await Assert.That(broadcaster.SubscriberCount).IsEqualTo(0);
    }

    [Test]
    public async Task LastEventId_Current_NeedsNoResync_StaleMalformedNeverIssuedOrFromAnotherEpoch_Does()
    {
        var time = new FakeTimeProvider();
        var previousRun = New(time);
        previousRun.Publish(Change());
        string previousId;
        using (var s = previousRun.Subscribe(null))
        {
            previousId = s.CurrentId;
        }

        time.Advance(TimeSpan.FromSeconds(1));
        var broadcaster = New(time);
        broadcaster.Publish(Change());
        string current;
        using (var s = broadcaster.Subscribe(null))
        {
            current = s.CurrentId;
        }

        using var upToDate = broadcaster.Subscribe(current);
        broadcaster.Publish(Change());
        using var stale = broadcaster.Subscribe(current);
        using var otherEpoch = broadcaster.Subscribe(previousId);
        using var malformed = broadcaster.Subscribe("not-an-id");
        using var neverIssued = broadcaster.Subscribe($"{broadcaster.Epoch}-7");
        using var fresh = broadcaster.Subscribe(null);

        await Assert.That(previousId).IsEqualTo($"{previousRun.Epoch}-1");
        await Assert.That(current).IsEqualTo($"{broadcaster.Epoch}-1");
        await Assert.That(upToDate.NeedsResync).IsFalse();
        await Assert.That(stale.NeedsResync).IsTrue();
        await Assert.That(otherEpoch.NeedsResync).IsTrue();
        await Assert.That(malformed.NeedsResync).IsTrue();
        await Assert.That(neverIssued.NeedsResync).IsTrue();
        await Assert.That(fresh.NeedsResync).IsFalse();
    }

    [Test]
    public async Task Stream_StartsWithHelloCarryingTheEpoch_ThenResyncWhenStale()
    {
        var broadcaster = New();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = broadcaster.StreamAsync("1-1", cts.Token).GetAsyncEnumerator(cts.Token);

        await stream.MoveNextAsync();
        var hello = (Contract.StreamHello)stream.Current.Data;
        await Assert.That(hello.Epoch).IsEqualTo(broadcaster.Epoch);
        await Assert.That(stream.Current.Id).IsEqualTo($"{broadcaster.Epoch}-0");
        await stream.MoveNextAsync();
        await Assert.That(stream.Current.Data.EventType).IsEqualTo("resync");
    }

    [Test]
    public async Task Heartbeat_IsSentWhileIdle_OnTheInjectedClock()
    {
        var broadcaster = New();
        using var subscription = broadcaster.Subscribe(null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new FakeTimeProvider();
        await using var stream = SseStreams.WithHeartbeat(subscription.Reader, clock, SseStreams.HeartbeatInterval, ChangeBroadcaster.Heartbeat, cts.Token)
            .GetAsyncEnumerator(cts.Token);

        var next = stream.MoveNextAsync().AsTask();
        clock.Advance(SseStreams.HeartbeatInterval - TimeSpan.FromSeconds(1));
        await Assert.That(next.IsCompleted).IsFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        await next;

        await Assert.That(stream.Current.Data.EventType).IsEqualTo("heartbeat");
        await Assert.That(stream.Current.Id).IsNull();
    }
}
