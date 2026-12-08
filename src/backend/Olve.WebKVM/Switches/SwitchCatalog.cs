using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Requests;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Adds, replaces and removes switches (<c>POST</c>, <c>PUT</c> and <c>DELETE /api/switches</c>): the one writer of the
/// switch store, so keys stay unique. The store's events do the rest: <see cref="SwitchMonitor"/> follows, refollows
/// or drops the switch, and the event registration publishes it. Removing a switch ends its requests first, so their
/// <c>failed</c> goes out before its <c>switch.removed</c>.
/// </summary>
public sealed class SwitchCatalog(EntityStore<KvmSwitch> switches, SwitchRequestQueue queue)
{
    private readonly Lock _lock = new();

    /// <summary>Adds the switch; a <see cref="KeyTakenProblem"/> when another switch has its key.</summary>
    public Result<KvmSwitch> Add(KvmSwitch kvmSwitch)
    {
        lock (_lock)
        {
            if (KeyTaken(kvmSwitch))
            {
                return new KeyTakenProblem(kvmSwitch.Key);
            }

            switches.Set(kvmSwitch);
            return kvmSwitch;
        }
    }

    /// <summary>
    /// Replaces the switch with the same id; a <see cref="NotFoundProblem"/> when there is none, a
    /// <see cref="KeyTakenProblem"/> when another switch has the key. The same configuration again changes nothing.
    /// </summary>
    public Result<KvmSwitch> Replace(KvmSwitch kvmSwitch)
    {
        lock (_lock)
        {
            if (!switches.Contains(kvmSwitch.Id))
            {
                return NotFound(kvmSwitch.Id);
            }

            if (KeyTaken(kvmSwitch))
            {
                return new KeyTakenProblem(kvmSwitch.Key);
            }

            switches.Set(kvmSwitch);
            return kvmSwitch;
        }
    }

    /// <summary>
    /// Replaces the switch with what <paramref name="change"/> makes of it, under the catalog's lock so nothing changes
    /// it meanwhile; a <see cref="NotFoundProblem"/> when there is none, <paramref name="change"/>'s problems, or a
    /// <see cref="KeyTakenProblem"/> when another switch has the key.
    /// </summary>
    public Result<KvmSwitch> Change(Id<KvmSwitch> switchId, Func<KvmSwitch, Result<KvmSwitch>> change)
    {
        lock (_lock)
        {
            if (!switches.TryGet(switchId, out var current) || current is null)
            {
                return NotFound(switchId);
            }

            if (change(current).TryPickProblems(out var problems, out var changed))
            {
                return problems;
            }

            if (KeyTaken(changed))
            {
                return new KeyTakenProblem(changed.Key);
            }

            switches.Set(changed);
            return changed;
        }
    }

    /// <summary>Whether no switch but <paramref name="except"/> has <paramref name="key"/>.</summary>
    public bool IsKeyFree(string key, Id<KvmSwitch>? except)
    {
        lock (_lock)
        {
            return !switches.List().Any(s => s.Id != except && string.Equals(s.Key, key, StringComparison.Ordinal));
        }
    }

    /// <summary>Removes the switch after failing its waiting and pressing requests; a <see cref="NotFoundProblem"/> when there is none.</summary>
    public Result<KvmSwitch> Remove(Id<KvmSwitch> switchId)
    {
        lock (_lock)
        {
            if (!switches.TryGet(switchId, out var kvmSwitch) || kvmSwitch is null)
            {
                return NotFound(switchId);
            }

            queue.Remove(kvmSwitch);
            _ = switches.Delete(switchId);
            return kvmSwitch;
        }
    }

    // Under _lock.
    private bool KeyTaken(KvmSwitch kvmSwitch) =>
        switches.List().Any(s => s.Id != kvmSwitch.Id && string.Equals(s.Key, kvmSwitch.Key, StringComparison.Ordinal));

    public static NotFoundProblem NotFound(Id<KvmSwitch> switchId) => new("Switch with id '{0}' was not found.", switchId.Value.Value);
}
