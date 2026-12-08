using Olve.Utilities.Ids;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Machines;

/// <summary>
/// A computer wired to one or more switches, and the input it sits on in each; kept across restarts with persistent
/// storage. Empty once every switch it sat on was removed. <see cref="ExpectedSignals"/> is the signal it should send
/// on some of those switches, at most one per switch and only for switches in <see cref="Inputs"/>.
/// </summary>
public sealed record Machine(Id<Machine> Id, string Name, IReadOnlyList<SwitchTarget> Inputs) : ITargetSet<Machine>
{
    /// <summary>None for a machine stored before expected signals.</summary>
    public IReadOnlyList<MachineExpectedSignal> ExpectedSignals { get; init; } = [];

    /// <summary>The same machine with only <paramref name="inputs"/>, and the expected signals on their switches.</summary>
    public Machine WithInputs(IReadOnlyList<SwitchTarget> inputs) => this with
    {
        Inputs = inputs,
        ExpectedSignals = [.. ExpectedSignals.Where(e => inputs.Any(t => t.SwitchId == e.SwitchId))],
    };

    /// <summary>What the machine expects on the switch; null when nothing.</summary>
    public ExpectedSignal? ExpectedOn(Id<KvmSwitch> switchId) => ExpectedSignals.FirstOrDefault(e => e.SwitchId == switchId)?.Signal;

    // The lists compare by value, so a machine read back from its snapshot equals the one stored.
    public bool Equals(Machine? other) =>
        other is not null
        && Id == other.Id
        && Name == other.Name
        && Inputs.SequenceEqual(other.Inputs)
        && ExpectedSignals.SequenceEqual(other.ExpectedSignals);

    public override int GetHashCode() => HashCode.Combine(Id, Name, Inputs.Count, ExpectedSignals.Count);
}
