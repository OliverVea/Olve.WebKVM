using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Signals;

/// <summary>
/// Each switch's active input checked against the expected signal of the machine on it, from what was last observed
/// of the switch and the machines as stored. Reads only; nothing here is stored.
/// </summary>
public sealed class SignalChecks(
    EntityStore<SwitchObservation, Id<KvmSwitch>> observations,
    EntityStore<Machine> machines)
{
    /// <summary>
    /// The check of the switch's active input as <paramref name="observation"/> shows it; null when the switch isn't
    /// on, or no machine on its active input expects a signal on it. With several such machines, the first by name.
    /// </summary>
    public SignalCheck? ForSwitch(Id<KvmSwitch> switchId, SwitchObservation? observation)
    {
        if (ActiveInput(observation) is not { } active)
        {
            return null;
        }

        var machine = machines.List()
            .Where(m => m.Inputs.Any(t => t.SwitchId == switchId && t.Input == active) && m.ExpectedOn(switchId) is not null)
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        return machine is null ? null : Check(machine, switchId, active, observation!.Signals);
    }

    /// <summary>The switch's check as last observed.</summary>
    public SignalCheck? ForSwitch(Id<KvmSwitch> switchId) => ForSwitch(switchId, Observed(switchId));

    /// <summary>One check per switch with an expected signal whose active input is the machine's.</summary>
    public IReadOnlyList<SignalCheck> ForMachine(Machine machine) =>
        [.. machine.ExpectedSignals
            .Select(e => (e.SwitchId, Input: machine.Inputs.FirstOrDefault(t => t.SwitchId == e.SwitchId)?.Input, Observation: Observed(e.SwitchId)))
            .Where(x => x.Input is { } input && ActiveInput(x.Observation) == input)
            .Select(x => Check(machine, x.SwitchId, x.Input!.Value, x.Observation!.Signals))];

    /// <summary>The switch's live signal on <paramref name="input"/>: while it is the active input and has settled; else null.</summary>
    public VideoSignal? Settled(Id<KvmSwitch> switchId, int input)
    {
        var observation = Observed(switchId);
        return ActiveInput(observation) == input ? observation!.Signals.SettledSignalOf(input) : null;
    }

    private static SignalCheck Check(Machine machine, Id<KvmSwitch> switchId, int input, SwitchSignals signals)
    {
        var (status, mismatches) = SignalComparer.Compare(machine.ExpectedOn(switchId)!, signals.SettledSignalOf(input));
        return new SignalCheck(switchId, input, machine.Id, status, mismatches);
    }

    private SwitchObservation? Observed(Id<KvmSwitch> switchId) =>
        observations.TryGet(switchId, out var observation) ? observation : null;

    private static int? ActiveInput(SwitchObservation? observation) =>
        observation is { Connected: true, State: { Power: KvmPower.On } on } ? on.ActiveInput : null;
}
