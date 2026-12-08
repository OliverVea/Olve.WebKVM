using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Targets;

/// <summary>
/// Adds, replaces and removes machines or profiles: the one writer of their store, so names stay unique whatever the
/// case and every input is one its switch has. A removed switch, or one with fewer inputs, is dropped from them here
/// (<see cref="SwitchReferences"/>); the store's events publish each change.
/// </summary>
public sealed class TargetSetCatalog<T>(EntityStore<T> store, EntityStore<KvmSwitch> switches, string noun)
    where T : class, ITargetSet<T>
{
    private readonly Lock _lock = new();

    /// <summary>"machine" or "profile", as problems name it.</summary>
    public string Noun => noun;

    /// <summary>Every set, by name.</summary>
    public IReadOnlyList<T> List()
    {
        lock (_lock)
        {
            return [.. store.List().OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Name, StringComparer.Ordinal)];
        }
    }

    public T? Find(Id<T> id) => store.TryGet(id, out var found) ? found : null;

    /// <summary>
    /// Adds the set: a problem for an input its switch doesn't have or two inputs on one switch, a
    /// <see cref="NotFoundProblem"/> for an unknown switch, a <see cref="NameTakenProblem"/> for a taken name.
    /// </summary>
    public Result<T> Add(T set)
    {
        lock (_lock)
        {
            if (Check(set).TryPickProblems(out var problems))
            {
                return problems;
            }

            store.Set(set);
            return set;
        }
    }

    /// <summary>Replaces the set with the same id, checked as <see cref="Add"/>; a <see cref="NotFoundProblem"/> when there is none.</summary>
    public Result<T> Replace(T set)
    {
        lock (_lock)
        {
            if (!store.Contains(set.Id))
            {
                return NotFound(set.Id);
            }

            if (Check(set).TryPickProblems(out var problems))
            {
                return problems;
            }

            store.Set(set);
            return set;
        }
    }

    /// <summary>Removes the set; a <see cref="NotFoundProblem"/> when there is none.</summary>
    public Result<T> Remove(Id<T> id)
    {
        lock (_lock)
        {
            if (!store.TryGet(id, out var set) || set is null)
            {
                return NotFound(id);
            }

            _ = store.Delete(id);
            return set;
        }
    }

    public NotFoundProblem NotFound(Id<T> id) => new("No {0} has the id '{1}'.", noun, id.Value.Value);

    /// <summary>Drops the inputs <paramref name="dropped"/> picks from every set: a removed switch's, or inputs it no longer has.</summary>
    public void Drop(Func<SwitchTarget, bool> dropped)
    {
        lock (_lock)
        {
            foreach (var set in store.List())
            {
                if (set.Inputs.Any(dropped))
                {
                    store.Set(set.WithInputs([.. set.Inputs.Where(t => !dropped(t))]));
                }
            }
        }
    }

    // Under _lock. One kind of problem at a time: 400, then 404, then 409.
    private Result Check(T set)
    {
        var twice = set.Inputs.GroupBy(t => t.SwitchId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (twice.Count > 0)
        {
            return Result.Concat([.. twice.Select(id => (Result)new ResultProblem("'inputs' has more than one input on switch '{0}'.", id.Value.Value))]);
        }

        var missing = set.Inputs.Where(t => !switches.Contains(t.SwitchId)).ToList();
        if (missing.Count > 0)
        {
            return Result.Concat([.. missing.Select(t => (Result)SwitchCatalog.NotFound(t.SwitchId))]);
        }

        var outOfRange = set.Inputs.Select(t => switches.TryGet(t.SwitchId, out var s) && s is not null ? s.CheckInput(t.Input) : Result.Success()).ToList();
        if (outOfRange.Any(r => r.TryPickProblems(out _)))
        {
            return Result.Concat([.. outOfRange]);
        }

        return store.List().Any(s => s.Id != set.Id && string.Equals(s.Name, set.Name, StringComparison.OrdinalIgnoreCase))
            ? new NameTakenProblem(noun, set.Name)
            : Result.Success();
    }
}
