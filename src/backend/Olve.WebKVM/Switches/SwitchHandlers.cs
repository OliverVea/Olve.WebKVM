using System.Text.RegularExpressions;
using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

// One handler class per contract operation. The store holds the switches as configured through the API; their state
// is the one SwitchMonitor last observed, never read from a XIAO on a request and never persisted.
internal static partial class SwitchMapping
{
    public static Contract.KvmSwitch ToContract(this SwitchReading reading) => new()
    {
        Id = reading.Switch.Id,
        Key = reading.Switch.Key,
        Name = reading.Switch.Name,
        InputCount = reading.Switch.InputCount,
        ReadsState = reading.Switch.ReadsState,
        Connection = reading.Switch.Connection switch
        {
            EspHomeConnection espHome => new Contract.EspHomeConnection { Address = espHome.Address.OriginalString },
            DeviceConnection device => new Contract.DeviceConnection
            {
                DeviceId = device.DeviceId.Value.Value,
                Firmware = reading.Device?.Firmware ?? string.Empty,
                UpdateAvailable = reading.Device?.UpdateAvailable,
                NeedsSetup = reading.Device?.NeedsSetup ?? true,
            },
            _ => throw new InvalidOperationException($"Switch '{reading.Switch.Key}' has a connection of an unknown kind."),
        },
        State = !reading.Connected
            ? Contract.SwitchState.Unavailable
            : reading.State?.Power switch
            {
                KvmPower.Starting => Contract.SwitchState.Starting,
                KvmPower.On => Contract.SwitchState.On,
                KvmPower.Off => Contract.SwitchState.Off,
                _ => Contract.SwitchState.Unknown,
            },
        ActiveInput = reading is { Connected: true, State: { Power: KvmPower.On } on } ? on.ActiveInput : null,
    };

    /// <summary>
    /// The ESPHome switch <c>POST</c> adds, under <paramref name="id"/>. Checks what the contract states but its generated
    /// validator, which has already run, doesn't: the key's and the address's patterns.
    /// </summary>
    public static Result<KvmSwitch> ToSwitch(this Contract.NewSwitch added, Id<KvmSwitch> id)
    {
        Uri? address = null;
        var checks = Result.Concat([CheckKey(added.Key), CheckAddress(added.Connection, out address)]);
        if (checks.TryPickProblems(out var problems))
        {
            return problems;
        }

        return new KvmSwitch(id, added.Key, added.Name, added.InputCount, new EspHomeConnection(address!), added.ReadsState);
    }

    /// <summary>
    /// <paramref name="current"/> with <c>PUT</c>'s settings: an ESPHome switch takes a new address when
    /// <c>connection</c> is given and keeps its own otherwise; a device switch takes no <c>connection</c>.
    /// </summary>
    public static Result<KvmSwitch> Apply(this Contract.SwitchSettings settings, KvmSwitch current)
    {
        var connection = current.Connection;
        Uri? address = null;
        var checks = Result.Concat(
        [
            CheckKey(settings.Key),
            settings.Connection is null ? Result.Success()
            : current.Connection is DeviceConnection
                ? new ResultProblem("Switch '{0}' is a device switch: its 'connection' comes from device setup and can't be set.", current.Key)
                : CheckAddress(settings.Connection, out address),
        ]);
        if (checks.TryPickProblems(out var problems))
        {
            return problems;
        }

        if (address is not null)
        {
            connection = new EspHomeConnection(address);
        }

        return current with
        {
            Key = settings.Key,
            Name = settings.Name,
            InputCount = settings.InputCount,
            ReadsState = settings.ReadsState,
            Connection = connection,
        };
    }

    public static Result CheckKey(string key) =>
        KeyPattern().IsMatch(key)
            ? Result.Success()
            : new ResultProblem("'key' must be lowercase letters, digits and dashes, starting with a letter or digit, at most 40 characters.");

    public static IReadOnlyList<Contract.Problem> NotFound(Id<KvmSwitch> id)
    {
        ResultProblem[] problems = [SwitchCatalog.NotFound(id)];
        return problems.ToContract();
    }

    private static Result CheckAddress(Contract.EspHomeConnection connection, out Uri? address)
    {
        address = null;
        return AddressPattern().IsMatch(connection.Address) && Uri.TryCreate(connection.Address, UriKind.Absolute, out address)
            ? Result.Success()
            : new ResultProblem("'connection.address' must be an http or https URL with a host and an optional port only, e.g. http://192.0.2.10.");
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex KeyPattern();

    // A scheme, a host and an optional port: no path, query, fragment or user info.
    [GeneratedRegex(@"^https?://[^\s/?#@]+/?$")]
    private static partial Regex AddressPattern();
}

[OperationHandler]
public sealed class ListSwitchesHandler(SwitchService switches) : Contract.ISwitchesListHandler
{
    public Task<Contract.SwitchesListResponse> HandleAsync(Contract.SwitchesListRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.SwitchesListResponse>(new Contract.SwitchesListResponse.Ok([.. switches.List().Select(r => r.ToContract())]));
}

[OperationHandler]
public sealed class GetSwitchHandler(EntityStore<KvmSwitch> store, SwitchService switches) : Contract.ISwitchesGetHandler
{
    public Task<Contract.SwitchesGetResponse> HandleAsync(Contract.SwitchesGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.SwitchesGetResponse>(store.TryGet(request.Id, out var kvmSwitch) && kvmSwitch is not null
            ? switches.Read(kvmSwitch).ToContract()
            : new Contract.SwitchesGetResponse.NotFound(SwitchMapping.NotFound(request.Id)));
}

/// <summary>Adds a switch: 201 with its location, 400 for invalid settings, 409 for a taken key; replayed per Idempotency-Key.</summary>
[OperationHandler]
public sealed class CreateSwitchHandler(SwitchCatalog catalog, SwitchService switches, SwitchCreateReplays replays) : Contract.ISwitchesCreateHandler
{
    public Task<Contract.SwitchesCreateResponse> HandleAsync(Contract.SwitchesCreateRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(replays.Answer(request.IdempotencyKey, () => Create(request.Body)));

    private Contract.SwitchesCreateResponse Create(Contract.NewSwitch body)
    {
        if (body.ToSwitch(Id.New<KvmSwitch>()).TryPickProblems(out var invalid, out var kvmSwitch))
        {
            return new Contract.SwitchesCreateResponse.BadRequest(invalid.ToContract());
        }

        if (catalog.Add(kvmSwitch).TryPickProblems(out var problems, out var added))
        {
            return new Contract.SwitchesCreateResponse.Conflict(problems.ToContract());
        }

        return new Contract.SwitchesCreateResponse.Created(
            switches.Read(added).ToContract(),
            $"/api/switches/{added.Id.Value.Value}");
    }
}

/// <summary>Replaces a switch's configuration: 200 with the switch, 400, 404 or 409.</summary>
[OperationHandler]
public sealed class UpdateSwitchHandler(SwitchCatalog catalog, SwitchService switches) : Contract.ISwitchesUpdateHandler
{
    public Task<Contract.SwitchesUpdateResponse> HandleAsync(Contract.SwitchesUpdateRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Update(request));

    private Contract.SwitchesUpdateResponse Update(Contract.SwitchesUpdateRequest request)
    {
        var invalid = false;
        var changed = catalog.Change(request.Id, current =>
        {
            var applied = request.Body.Apply(current);
            invalid = applied.TryPickProblems(out _, out _);
            return applied;
        });
        if (changed.TryPickProblems(out var problems, out var replaced))
        {
            return invalid ? new Contract.SwitchesUpdateResponse.BadRequest(problems.ToContract())
                : problems.TryPickProblem<NotFoundProblem>(out _) ? new Contract.SwitchesUpdateResponse.NotFound(problems.ToContract())
                : new Contract.SwitchesUpdateResponse.Conflict(problems.ToContract());
        }

        return switches.Read(replaced).ToContract();
    }
}

/// <summary>Removes a switch: 204, or 404 when there is none (a repeat included). A device switch's device is revoked.</summary>
[OperationHandler]
public sealed class DeleteSwitchHandler(SwitchCatalog catalog, DeviceHub devices) : Contract.ISwitchesDeleteHandler
{
    public Task<Contract.SwitchesDeleteResponse> HandleAsync(Contract.SwitchesDeleteRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Remove(request.Id).TryPickProblems(out var problems, out var removed))
        {
            return Task.FromResult<Contract.SwitchesDeleteResponse>(new Contract.SwitchesDeleteResponse.NotFound(problems.ToContract()));
        }

        if (removed.Connection is DeviceConnection connection)
        {
            devices.Revoke(connection.DeviceId);
        }

        return Task.FromResult<Contract.SwitchesDeleteResponse>(new Contract.SwitchesDeleteResponse.NoContent());
    }
}
