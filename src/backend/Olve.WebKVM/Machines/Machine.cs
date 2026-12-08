using Olve.Utilities.Ids;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Machines;

/// <summary>
/// A computer wired to one or more switches, and the input it sits on in each; kept across restarts with persistent
/// storage. Empty once every switch it sat on was removed.
/// </summary>
public sealed record Machine(Id<Machine> Id, string Name, IReadOnlyList<SwitchTarget> Inputs) : ITargetSet<Machine>
{
    public Machine WithInputs(IReadOnlyList<SwitchTarget> inputs) => this with { Inputs = inputs };

    // The inputs compare by value, so a machine read back from its snapshot equals the one stored.
    public bool Equals(Machine? other) => other is not null && Id == other.Id && Name == other.Name && Inputs.SequenceEqual(other.Inputs);

    public override int GetHashCode() => HashCode.Combine(Id, Name, Inputs.Count);
}
