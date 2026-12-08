using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Streaming;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Streaming;

public sealed class ChangeEventRegistrationTests : IDisposable
{
    private static readonly KvmSwitch Kvm = new(Id.New<KvmSwitch>(), "kvm-1", "HDMI KVM 1", 4);

    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly EntityStore<SwitchRequest> _requests = new([]);
    private readonly ChangeBroadcaster _broadcaster = new(new FakeTimeProvider(), NullLogger<ChangeBroadcaster>.Instance);
    private readonly ChangeSubscription _subscription;

    public ChangeEventRegistrationTests()
    {
        _ = new ChangeEventRegistration(new EntityStore<KvmSwitch>([Kvm]), _observations, _requests, _broadcaster).OnStartupAsync(CancellationToken.None);
        _subscription = _broadcaster.Subscribe(null);
    }

    public void Dispose() => _subscription.Dispose();

    private List<Contract.KvmEvent> Drain()
    {
        var items = new List<Contract.KvmEvent>();
        while (_subscription.Reader.TryRead(out var item))
        {
            items.Add(item.Data);
        }

        return items;
    }

    private static string Json(Contract.KvmEvent payload) => JsonSerializer.Serialize(payload, Contract.ServiceJsonContext.Default.KvmEvent);

    [Test]
    public async Task Observation_PublishesTheFullSwitch_AsGetAnswersIt()
    {
        _observations.Set(new SwitchObservation(Kvm.Id, new KvmState(KvmPower.On, 2)));
        _observations.Set(new SwitchObservation(Kvm.Id, null));

        var events = Drain().Cast<Contract.SwitchStateEvent>().ToList();

        await Assert.That(events.Count).IsEqualTo(2);
        await Assert.That(events[0].Id).IsEqualTo(Kvm.Id);
        await Assert.That(events[0].Name).IsEqualTo("HDMI KVM 1");
        await Assert.That(events[0].InputCount).IsEqualTo(4);
        await Assert.That(events[0].State).IsEqualTo(Contract.SwitchState.On);
        await Assert.That(events[0].ActiveInput).IsEqualTo(2);
        await Assert.That(events[1].State).IsEqualTo(Contract.SwitchState.Unknown);
        await Assert.That(events[1].ActiveInput).IsNull();
        await Assert.That(Json(events[0])).StartsWith($$"""{"type":"switch.state","id":"{{Kvm.Id.Value.Value}}","key":"kvm-1",""");
    }

    [Test]
    public async Task UnchangedObservation_PublishesNothing()
    {
        _observations.Set(new SwitchObservation(Kvm.Id, new KvmState(KvmPower.On, 2)));
        Drain();

        _observations.Set(new SwitchObservation(Kvm.Id, new KvmState(KvmPower.On, 2)));

        await Assert.That(Drain()).IsEmpty();
    }

    [Test]
    public async Task Request_EachStatus_PublishesTheFullRequest_InOrder()
    {
        var time = new FakeTimeProvider();
        using var queue = new SwitchRequestQueue(_requests, new FakeKvmDriver(), time);

        var accepted = queue.Accept(Kvm, 3);
        await queue.IdleAsync(Kvm.Id);

        var events = Drain().Cast<Contract.SwitchRequestEvent>().ToList();
        await Assert.That(events.Select(e => e.Status)).IsEquivalentTo(
            [Contract.SwitchRequestStatus.Pending, Contract.SwitchRequestStatus.Pressing, Contract.SwitchRequestStatus.Done],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(events.All(e => e.RequestId == accepted.Id && e.SwitchId == Kvm.Id && e.Input == 3)).IsTrue();
        await Assert.That(Json(events[0])).StartsWith($$"""{"type":"switch-request","requestId":"{{accepted.Id.Value.Value}}",""");
    }

    [Test]
    public async Task Request_PastItsRetention_IsDeletedWithoutAnEvent()
    {
        var time = new FakeTimeProvider();
        using var queue = new SwitchRequestQueue(_requests, new FakeKvmDriver(), time);
        var accepted = queue.Accept(Kvm, 3);
        await queue.IdleAsync(Kvm.Id);
        Drain();

        time.Advance(SwitchRequestQueue.Retention + TimeSpan.FromSeconds(1));

        await Assert.That(queue.Find(accepted.Id)).IsNull();
        await Assert.That(Drain()).IsEmpty();
    }
}
