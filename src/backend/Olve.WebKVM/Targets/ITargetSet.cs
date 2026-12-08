using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;
using Olve.WebKVM.Requests;

namespace Olve.WebKVM.Targets;

/// <summary>A named set of switch inputs, at most one per switch: a machine or a profile.</summary>
public interface ITargetSet<T> : IHasId<Id<T>>
    where T : ITargetSet<T>
{
    string Name { get; }

    IReadOnlyList<SwitchTarget> Inputs { get; }

    /// <summary>The same set with only <paramref name="inputs"/>.</summary>
    T WithInputs(IReadOnlyList<SwitchTarget> inputs);
}
