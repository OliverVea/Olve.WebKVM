using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Stores;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Profiles;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Keeps machines and profiles to the switches there are: a removed switch is dropped from them and its log forgotten,
/// and a switch with fewer inputs loses the inputs it no longer has. At startup it drops what a snapshot still holds of
/// switches that are gone.
/// </summary>
public sealed class SwitchReferences(
    EntityStore<KvmSwitch> switches,
    TargetSetCatalog<Machine> machines,
    TargetSetCatalog<Profile> profiles,
    SwitchLogs logs) : IAsyncOnStartup
{
    /// <summary>
    /// After the event registration (1), so <c>switch.removed</c> goes out before the changes it makes, and after the
    /// monitor (2), whose follow of a removed switch has stopped before its log is forgotten.
    /// </summary>
    public int Priority => 3;

    public Task OnStartupAsync(CancellationToken cancellationToken)
    {
        switches.OnDeleted.Subscribe(e =>
        {
            Drop(t => t.SwitchId == e.Id);
            logs.Forget(e.Id);
        });
        switches.OnUpdated.Subscribe(e =>
        {
            if (e.After.InputCount < e.Before.InputCount)
            {
                Drop(t => t.SwitchId == e.After.Id && t.Input > e.After.InputCount);
            }
        });
        Drop(t => !switches.TryGet(t.SwitchId, out var kvmSwitch) || kvmSwitch is null || t.Input > kvmSwitch.InputCount);
        return Task.CompletedTask;
    }

    private void Drop(Func<SwitchTarget, bool> dropped)
    {
        machines.Drop(dropped);
        profiles.Drop(dropped);
    }
}
