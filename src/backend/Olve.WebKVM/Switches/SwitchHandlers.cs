using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

// One handler class per contract operation. The store holds the configured switches; their state is
// read from the switch through SwitchService on every request and never stored.
internal static class SwitchMapping
{
    public static Contract.KvmSwitch ToContract(this SwitchReading reading) => new()
    {
        Id = reading.Switch.Id,
        Key = reading.Switch.Key,
        Name = reading.Switch.Name,
        InputCount = reading.Switch.InputCount,
        State = reading.State?.Power switch
        {
            KvmPower.Starting => Contract.SwitchState.Starting,
            KvmPower.On => Contract.SwitchState.On,
            KvmPower.Off => Contract.SwitchState.Off,
            _ => Contract.SwitchState.Unknown,
        },
        ActiveInput = reading.State is { Power: KvmPower.On } on ? on.ActiveInput : null,
    };

    public static IReadOnlyList<Contract.Problem> NotFound(Id<KvmSwitch> id)
    {
        ResultProblem[] problems = [new NotFoundProblem("Switch with id '{0}' was not found.", id.Value.Value)];
        return problems.ToContract();
    }
}

[OperationHandler]
public sealed class ListSwitchesHandler(SwitchService switches) : Contract.ISwitchesListHandler
{
    public async Task<Contract.SwitchesListResponse> HandleAsync(Contract.SwitchesListRequest request, CancellationToken cancellationToken) =>
        new Contract.SwitchesListResponse.Ok([.. (await switches.ListAsync(cancellationToken)).Select(r => r.ToContract())]);
}

[OperationHandler]
public sealed class GetSwitchHandler(EntityStore<KvmSwitch> store, SwitchService switches) : Contract.ISwitchesGetHandler
{
    public async Task<Contract.SwitchesGetResponse> HandleAsync(Contract.SwitchesGetRequest request, CancellationToken cancellationToken)
    {
        if (!store.TryGet(request.Id, out var kvmSwitch) || kvmSwitch is null)
        {
            return new Contract.SwitchesGetResponse.NotFound(SwitchMapping.NotFound(request.Id));
        }

        return (await switches.ReadAsync(kvmSwitch, cancellationToken)).ToContract();
    }
}
