using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Signals;

namespace Olve.WebKVM.Switches;

/// <summary>
/// The switches with their observed state, which <see cref="SwitchMonitor"/> keeps, and a device switch's device. Reads
/// only: it never presses and never calls a XIAO.
/// </summary>
public sealed class SwitchService(
    EntityStore<KvmSwitch> switches,
    EntityStore<SwitchObservation, Id<KvmSwitch>> observations,
    DeviceViews devices,
    SignalChecks checks)
{
    /// <summary>Every switch with its state, by key.</summary>
    public IReadOnlyList<SwitchReading> List() =>
        [.. switches.List().OrderBy(s => s.Key, StringComparer.Ordinal).Select(Read)];

    /// <summary>The switch with what was last observed of it; unavailable before anything was.</summary>
    public SwitchReading Read(KvmSwitch kvmSwitch) =>
        observations.TryGet(kvmSwitch.Id, out var observation) && observation is not null
            ? Read(kvmSwitch, observation)
            : Read(kvmSwitch, false, null);

    /// <summary>The switch as <paramref name="observation"/> shows it.</summary>
    public SwitchReading Read(KvmSwitch kvmSwitch, SwitchObservation observation) =>
        Read(kvmSwitch, observation.Connected, observation.State) with
        {
            Signals = observation.Signals,
            SignalCheck = checks.ForSwitch(kvmSwitch.Id, observation),
        };

    /// <summary>The switch as observed: <paramref name="connected"/>, in <paramref name="state"/>.</summary>
    public SwitchReading Read(KvmSwitch kvmSwitch, bool connected, KvmState? state) =>
        new(kvmSwitch, connected, state) { Device = devices.Of(kvmSwitch) };
}
