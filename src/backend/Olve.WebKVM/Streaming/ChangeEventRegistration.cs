using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Streaming;

/// <summary>
/// Store changes become <c>/api/events</c>: the one place events are published (handlers never publish). A switch
/// added or changed, or its observation added or changed, becomes <c>switch.state</c> with the full switch; a switch
/// removed becomes <c>switch.removed</c>; a request added or changed becomes <c>switch-request</c> with the full
/// request. Payloads come from the change itself, a changed switch with what was last observed of it (unavailable
/// once its address or <c>readsState</c> changed), so events go out in the order the stores changed. Other deletions
/// (a request past its retention, a removed switch's observation) are not events.
/// </summary>
public sealed class ChangeEventRegistration(
    EntityStore<KvmSwitch> switches,
    EntityStore<SwitchObservation, Id<KvmSwitch>> observations,
    EntityStore<SwitchRequest> requests,
    ChangeBroadcaster broadcaster) : IAsyncOnStartup
{
    /// <summary>Before the monitor (2) follows a switch and writes its first observation.</summary>
    public int Priority => 1;

    public Task OnStartupAsync(CancellationToken cancellationToken)
    {
        switches.OnAdded.Subscribe(e => broadcaster.Publish(new SwitchReading(e.Entity, false, null).ToEvent()));
        switches.OnUpdated.Subscribe(e => broadcaster.Publish(Reading(e.Before, e.After).ToEvent()));
        switches.OnDeleted.Subscribe(e => broadcaster.Publish(new Contract.SwitchRemovedEvent { Id = e.Entity.Id, Key = e.Entity.Key }));
        observations.OnAdded.Subscribe(e => Publish(e.Entity));
        observations.OnUpdated.Subscribe(e => Publish(e.After));
        requests.OnAdded.Subscribe(e => broadcaster.Publish(e.Entity.ToEvent()));
        requests.OnUpdated.Subscribe(e => broadcaster.Publish(e.After.ToEvent()));
        return Task.CompletedTask;
    }

    private SwitchReading Reading(KvmSwitch before, KvmSwitch after) =>
        before.SameLink(after) && observations.TryGet(after.Id, out var observed) && observed is not null
            ? new SwitchReading(after, observed.Connected, observed.State)
            : new SwitchReading(after, false, null);

    private void Publish(SwitchObservation observation)
    {
        if (switches.TryGet(observation.Id, out var kvmSwitch) && kvmSwitch is not null)
        {
            broadcaster.Publish(new SwitchReading(kvmSwitch, observation.Connected, observation.State).ToEvent());
        }
    }
}

internal static class LiveEvents
{
    /// <summary>The switch as <c>GET /api/switches/{id}</c> answers it.</summary>
    public static Contract.SwitchStateEvent ToEvent(this SwitchReading reading)
    {
        var body = reading.ToContract();
        return new Contract.SwitchStateEvent
        {
            Id = body.Id,
            Key = body.Key,
            Name = body.Name,
            InputCount = body.InputCount,
            Address = body.Address,
            ReadsState = body.ReadsState,
            State = body.State,
            ActiveInput = body.ActiveInput,
        };
    }

    /// <summary>The request as <c>GET /api/switch-requests/{requestId}</c> answers it.</summary>
    public static Contract.SwitchRequestEvent ToEvent(this SwitchRequest request)
    {
        var body = request.ToContract();
        return new Contract.SwitchRequestEvent
        {
            RequestId = body.RequestId,
            SwitchId = body.SwitchId,
            Input = body.Input,
            Status = body.Status,
            Problem = body.Problem,
            CreatedAt = body.CreatedAt,
            UpdatedAt = body.UpdatedAt,
        };
    }
}
