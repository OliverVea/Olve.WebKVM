using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Streaming;

/// <summary>
/// Store changes become <c>/api/events</c>: the one place events are published (handlers never publish). A switch
/// added or changed, or its observation added or changed, becomes <c>switch.state</c> with the full switch; a switch
/// removed becomes <c>switch.removed</c>; a request added or changed becomes <c>switch-request</c> with the full
/// request. A device changed (its firmware, or revoked) becomes <c>switch.state</c> for its switch; a device setup
/// added or changed becomes <c>device-setup</c>. Payloads come from the change itself, a changed switch with what was
/// last observed of it (unavailable once its connection or <c>readsState</c> changed), so events go out in the order
/// the stores changed. Other deletions (a request or setup past its retention, a removed switch's observation) are not
/// events.
/// </summary>
public sealed class ChangeEventRegistration(
    EntityStore<KvmSwitch> switches,
    EntityStore<SwitchObservation, Id<KvmSwitch>> observations,
    EntityStore<SwitchRequest> requests,
    EntityStore<Device> devices,
    EntityStore<DeviceSetup> setups,
    SwitchService readings,
    ChangeBroadcaster broadcaster) : IAsyncOnStartup
{
    /// <summary>Before the monitor (2) follows a switch and writes its first observation.</summary>
    public int Priority => 1;

    public Task OnStartupAsync(CancellationToken cancellationToken)
    {
        switches.OnAdded.Subscribe(e => broadcaster.Publish(readings.Read(e.Entity, false, null).ToEvent()));
        switches.OnUpdated.Subscribe(e => broadcaster.Publish(Reading(e.Before, e.After).ToEvent()));
        switches.OnDeleted.Subscribe(e => broadcaster.Publish(new Contract.SwitchRemovedEvent { Id = e.Entity.Id, Key = e.Entity.Key }));
        observations.OnAdded.Subscribe(e => Publish(e.Entity));
        observations.OnUpdated.Subscribe(e => Publish(e.After));
        requests.OnAdded.Subscribe(e => broadcaster.Publish(e.Entity.ToEvent()));
        requests.OnUpdated.Subscribe(e => broadcaster.Publish(e.After.ToEvent()));
        devices.OnUpdated.Subscribe(e => Publish(e.After));
        setups.OnAdded.Subscribe(e => broadcaster.Publish(e.Entity.ToEvent()));
        setups.OnUpdated.Subscribe(e => broadcaster.Publish(e.After.ToEvent()));
        return Task.CompletedTask;
    }

    private SwitchReading Reading(KvmSwitch before, KvmSwitch after) =>
        before.SameLink(after) && observations.TryGet(after.Id, out var observed) && observed is not null
            ? readings.Read(after, observed.Connected, observed.State)
            : readings.Read(after, false, null);

    private void Publish(SwitchObservation observation)
    {
        if (switches.TryGet(observation.Id, out var kvmSwitch) && kvmSwitch is not null)
        {
            broadcaster.Publish(readings.Read(kvmSwitch, observation.Connected, observation.State).ToEvent());
        }
    }

    // The device's switch, while it is still the device's.
    private void Publish(Device device)
    {
        if (switches.TryGet(device.SwitchId, out var kvmSwitch) && kvmSwitch?.Connection is DeviceConnection connection && connection.DeviceId == device.Id)
        {
            broadcaster.Publish(readings.Read(kvmSwitch).ToEvent());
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
            ReadsState = body.ReadsState,
            Connection = body.Connection,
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
