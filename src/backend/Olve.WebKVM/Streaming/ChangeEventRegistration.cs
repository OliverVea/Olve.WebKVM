using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Presets;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Streaming;

/// <summary>
/// Store changes become <c>/api/events</c>: the one place events are published (handlers never publish). A switch
/// added or changed, or its observation added or changed, becomes <c>switch.state</c> with the full switch; a switch
/// removed becomes <c>switch.removed</c>; a request added or changed becomes <c>switch-request</c> with the full
/// request. A device changed (its firmware, or revoked) becomes <c>switch.state</c> for its switch; a device setup
/// added or changed becomes <c>device-setup</c>. A machine or preset added or changed becomes <c>machine.changed</c>
/// or <c>preset.changed</c>, removed <c>machine.removed</c> or <c>preset.removed</c>; a new line in a switch's log
/// becomes <c>switch.log</c>. A switch's signal check (<see cref="SignalChecks"/>) that changes with an observation or
/// a machine sends <c>switch.state</c> (unless the observation's own already showed it), then <c>machine.changed</c> for
/// the machines it was and is about, then <c>signal.degraded</c> when it is degraded; an observation whose output started
/// failing then sends <c>output.failing</c>. Payloads come from the change itself, a changed switch with what was last observed of it
/// (unavailable once its connection or <c>readsState</c> changed), so events go out in the order the stores changed.
/// Other deletions (a request or setup past its retention, a removed switch's observation) are not events.
/// </summary>
public sealed class ChangeEventRegistration(
    EntityStore<KvmSwitch> switches,
    EntityStore<SwitchObservation, Id<KvmSwitch>> observations,
    EntityStore<SwitchRequest> requests,
    EntityStore<Device> devices,
    EntityStore<DeviceSetup> setups,
    SwitchService readings,
    ChangeBroadcaster broadcaster,
    EntityStore<Machine> machines,
    EntityStore<Preset> presets,
    SwitchLogs logs,
    SignalChecks checks) : IAsyncOnStartup
{
    // The last signal check per switch, so only a change is sent. Checks are compared and sent under _lock.
    private readonly Lock _lock = new();
    private readonly Dictionary<Id<KvmSwitch>, SignalCheck> _checks = [];

    /// <summary>Before the monitor (2) follows a switch and writes its first observation.</summary>
    public int Priority => 1;

    public Task OnStartupAsync(CancellationToken cancellationToken)
    {
        switches.OnAdded.Subscribe(e => broadcaster.Publish(readings.Read(e.Entity, false, null).ToEvent()));
        switches.OnUpdated.Subscribe(e => broadcaster.Publish(Reading(e.Before, e.After).ToEvent()));
        switches.OnDeleted.Subscribe(e =>
        {
            broadcaster.Publish(new Contract.SwitchRemovedEvent { Id = e.Entity.Id, Key = e.Entity.Key });
            lock (_lock)
            {
                _checks.Remove(e.Entity.Id);
            }
        });
        observations.OnAdded.Subscribe(e => Observed(null, e.Entity));
        observations.OnUpdated.Subscribe(e => Observed(e.Before, e.After));
        requests.OnAdded.Subscribe(e => broadcaster.Publish(e.Entity.ToEvent()));
        requests.OnUpdated.Subscribe(e => broadcaster.Publish(e.After.ToEvent()));
        devices.OnUpdated.Subscribe(e => Publish(e.After));
        setups.OnAdded.Subscribe(e => broadcaster.Publish(e.Entity.ToEvent()));
        setups.OnUpdated.Subscribe(e => broadcaster.Publish(e.After.ToEvent()));
        machines.OnAdded.Subscribe(e => MachineChanged(e.Entity.Id, () => broadcaster.Publish(e.Entity.ToEvent(checks))));
        machines.OnUpdated.Subscribe(e => MachineChanged(e.After.Id, () => broadcaster.Publish(e.After.ToEvent(checks))));
        machines.OnDeleted.Subscribe(e => MachineChanged(
            e.Entity.Id,
            () => broadcaster.Publish(new Contract.MachineRemovedEvent { Id = e.Entity.Id, Name = e.Entity.Name })));
        presets.OnAdded.Subscribe(e => broadcaster.Publish(e.Entity.ToEvent()));
        presets.OnUpdated.Subscribe(e => broadcaster.Publish(e.After.ToEvent()));
        presets.OnDeleted.Subscribe(e => broadcaster.Publish(new Contract.PresetRemovedEvent { Id = e.Entity.Id, Name = e.Entity.Name }));
        logs.OnAppended((switchId, entry) => broadcaster.Publish(new Contract.SwitchLogEvent { SwitchId = switchId, Lines = [entry.ToContract()] }));
        return Task.CompletedTask;
    }

    private SwitchReading Reading(KvmSwitch before, KvmSwitch after) =>
        before.SameLink(after) && observations.TryGet(after.Id, out var observed) && observed is not null
            ? readings.Read(after, observed)
            : readings.Read(after, false, null);

    // The observation's switch.state, then what its signal check changed, then output.failing when its output started failing.
    private void Observed(SwitchObservation? before, SwitchObservation observation)
    {
        lock (_lock)
        {
            Publish(observation);
            Recheck(observation.Id, checks.ForSwitch(observation.Id, observation), publishSwitch: false, sentMachine: null);
            if (Failing(observation) && !Failing(before) && switches.TryGet(observation.Id, out _))
            {
                broadcaster.Publish(new Contract.OutputFailingEvent
                {
                    SwitchId = observation.Id,
                    Reason = OutputFailures.Reason,
                    Hint = OutputFailures.Hint,
                });
            }
        }
    }

    private static bool Failing(SwitchObservation? observation) =>
        observation is { Connected: true, Signals.Output: OutputSink.Failing };

    // The machine's own event, then every switch whose check it changed.
    private void MachineChanged(Id<Machine> machineId, Action publish)
    {
        lock (_lock)
        {
            publish();
            foreach (var kvmSwitch in switches.List())
            {
                Recheck(kvmSwitch.Id, checks.ForSwitch(kvmSwitch.Id), publishSwitch: true, sentMachine: machineId);
            }
        }
    }

    // Under _lock.
    private void Recheck(Id<KvmSwitch> switchId, SignalCheck? now, bool publishSwitch, Id<Machine>? sentMachine)
    {
        var before = _checks.GetValueOrDefault(switchId);
        if (Equals(before, now))
        {
            return;
        }

        if (now is null)
        {
            _checks.Remove(switchId);
        }
        else
        {
            _checks[switchId] = now;
        }

        if (publishSwitch && switches.TryGet(switchId, out var kvmSwitch) && kvmSwitch is not null)
        {
            broadcaster.Publish(readings.Read(kvmSwitch).ToEvent());
        }

        foreach (var machineId in new[] { before?.MachineId, now?.MachineId }.OfType<Id<Machine>>().Distinct())
        {
            if (machineId != sentMachine && machines.TryGet(machineId, out var machine) && machine is not null)
            {
                broadcaster.Publish(machine.ToEvent(checks));
            }
        }

        if (now is { Status: SignalCheckStatus.Degraded })
        {
            broadcaster.Publish(now.ToDegradedEvent());
        }
    }

    private void Publish(SwitchObservation observation)
    {
        if (switches.TryGet(observation.Id, out var kvmSwitch) && kvmSwitch is not null)
        {
            broadcaster.Publish(readings.Read(kvmSwitch, observation).ToEvent());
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
            Inputs = body.Inputs,
            Output = body.Output,
            OutputFailure = body.OutputFailure,
            OutputSignal = body.OutputSignal,
            SignalCheck = body.SignalCheck,
        };
    }

    /// <summary>The machine as <c>GET /api/machines/{id}</c> answers it.</summary>
    public static Contract.MachineChangedEvent ToEvent(this Machine machine, SignalChecks checks)
    {
        var body = machine.ToContract(checks);
        return new Contract.MachineChangedEvent
        {
            Id = body.Id,
            Name = body.Name,
            Inputs = body.Inputs,
            ExpectedSignals = body.ExpectedSignals,
            SignalChecks = body.SignalChecks,
        };
    }

    /// <summary>The preset as <c>GET /api/presets/{id}</c> answers it.</summary>
    public static Contract.PresetChangedEvent ToEvent(this Preset preset) => new()
    {
        Id = preset.Id,
        Name = preset.Name,
        Inputs = preset.Inputs.ToContract(),
    };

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
