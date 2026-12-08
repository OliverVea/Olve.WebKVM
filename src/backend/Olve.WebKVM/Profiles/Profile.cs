using Olve.Utilities.Ids;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Profiles;

/// <summary>
/// The input to set on each of some switches, applied at once; kept across restarts with persistent storage. Empty
/// once every switch it set was removed.
/// </summary>
public sealed record Profile(Id<Profile> Id, string Name, IReadOnlyList<SwitchTarget> Inputs) : ITargetSet<Profile>
{
    public Profile WithInputs(IReadOnlyList<SwitchTarget> inputs) => this with { Inputs = inputs };

    // The inputs compare by value, so a profile read back from its snapshot equals the one stored.
    public bool Equals(Profile? other) => other is not null && Id == other.Id && Name == other.Name && Inputs.SequenceEqual(other.Inputs);

    public override int GetHashCode() => HashCode.Combine(Id, Name, Inputs.Count);
}
