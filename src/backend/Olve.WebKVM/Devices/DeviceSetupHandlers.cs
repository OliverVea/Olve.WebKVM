using System.Text.RegularExpressions;
using Olve.Results;
using Olve.TypeSpec;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Devices;

internal static class DeviceSetupMapping
{
    public static Contract.DeviceSetup ToContract(this DeviceSetup setup) => new()
    {
        Id = setup.Id,
        Key = setup.Key,
        Name = setup.Name,
        InputCount = setup.InputCount,
        ReadsState = setup.ReadsState,
        SwitchId = setup.SwitchId,
        Status = ToContract(setup.Status),
        ExpiresAt = setup.ExpiresAt,
        Device = ToContract(setup.Device),
        AttemptsLeft = setup.AttemptsLeft,
    };

    /// <summary>The setup as <c>device-setup</c> on <c>/api/events</c>: never its setup code.</summary>
    public static Contract.DeviceSetupEvent ToEvent(this DeviceSetup setup) => new()
    {
        Id = setup.Id,
        Key = setup.Key,
        Name = setup.Name,
        InputCount = setup.InputCount,
        ReadsState = setup.ReadsState,
        SwitchId = setup.SwitchId,
        Status = ToContract(setup.Status),
        ExpiresAt = setup.ExpiresAt,
        Device = ToContract(setup.Device),
        AttemptsLeft = setup.AttemptsLeft,
    };

    public static Contract.IssuedDeviceSetup ToContract(this IssuedSetup issued, string linkHost) => new()
    {
        Id = issued.Setup.Id,
        Key = issued.Setup.Key,
        Name = issued.Setup.Name,
        InputCount = issued.Setup.InputCount,
        ReadsState = issued.Setup.ReadsState,
        SwitchId = issued.Setup.SwitchId,
        Status = ToContract(issued.Setup.Status),
        ExpiresAt = issued.Setup.ExpiresAt,
        Device = ToContract(issued.Setup.Device),
        AttemptsLeft = issued.Setup.AttemptsLeft,
        SetupCode = SetupCodes.Format(issued.Code),
        LinkHost = linkHost,
    };

    private static Contract.SetupDevice? ToContract(SetupDeviceInfo? device) =>
        device is null ? null : new Contract.SetupDevice { Chip = device.Chip, Firmware = device.Firmware };

    private static Contract.DeviceSetupStatus ToContract(DeviceSetupStatus status) =>
        status switch
        {
            DeviceSetupStatus.Waiting => Contract.DeviceSetupStatus.Waiting,
            DeviceSetupStatus.Confirming => Contract.DeviceSetupStatus.Confirming,
            DeviceSetupStatus.Ready => Contract.DeviceSetupStatus.Ready,
            DeviceSetupStatus.Cancelled => Contract.DeviceSetupStatus.Cancelled,
            _ => Contract.DeviceSetupStatus.Expired,
        };
}

/// <summary>Issues a setup code: 201 with the setup, its code and the link host; 400, 404 (<c>switchId</c>) or 409 (key).</summary>
[OperationHandler]
public sealed class CreateDeviceSetupHandler(DeviceSetups setups, DeviceSettings settings, IHttpContextAccessor http) : Contract.IDeviceSetupsCreateHandler
{
    public Task<Contract.DeviceSetupsCreateResponse> HandleAsync(Contract.DeviceSetupsCreateRequest request, CancellationToken cancellationToken)
    {
        if (setups.Create(request.Body).TryPickProblems(out var problems, out var issued))
        {
            return Task.FromResult<Contract.DeviceSetupsCreateResponse>(
                problems.TryPickProblem<NotFoundProblem>(out _) ? new Contract.DeviceSetupsCreateResponse.NotFound(problems.ToContract())
                : problems.TryPickProblem<KeyTakenProblem>(out _) ? new Contract.DeviceSetupsCreateResponse.Conflict(problems.ToContract())
                : new Contract.DeviceSetupsCreateResponse.BadRequest(problems.ToContract()));
        }

        // Unset, the host this request came through: the one the Add device page was opened on.
        var linkHost = settings.LinkHost ?? http.HttpContext?.Request.Host.Value ?? string.Empty;
        return Task.FromResult<Contract.DeviceSetupsCreateResponse>(new Contract.DeviceSetupsCreateResponse.Created(
            issued.ToContract(linkHost),
            $"/api/device-setups/{issued.Setup.Id.Value.Value}"));
    }
}

[OperationHandler]
public sealed class GetDeviceSetupHandler(DeviceSetups setups) : Contract.IDeviceSetupsGetHandler
{
    public Task<Contract.DeviceSetupsGetResponse> HandleAsync(Contract.DeviceSetupsGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.DeviceSetupsGetResponse>(setups.Get(request.Id) is { } setup
            ? setup.ToContract()
            : new Contract.DeviceSetupsGetResponse.NotFound(DeviceSetupProblems.NotFound(request.Id)));
}

/// <summary>Confirms the device with its code: 200 <c>ready</c>; 400 for a wrong code, with the attempts left; 404; 409.</summary>
[OperationHandler]
public sealed partial class ConfirmDeviceSetupHandler(DeviceSetups setups) : Contract.IDeviceSetupsConfirmHandler
{
    public async Task<Contract.DeviceSetupsConfirmResponse> HandleAsync(Contract.DeviceSetupsConfirmRequest request, CancellationToken cancellationToken)
    {
        if (!CodePattern().IsMatch(request.Body.Code))
        {
            ResultProblem[] invalid = [new("'code' must be the 6 digits the device's setup page shows.")];
            return new Contract.DeviceSetupsConfirmResponse.BadRequest(invalid.ToContract());
        }

        if ((await setups.ConfirmAsync(request.Id, request.Body.Code)).TryPickProblems(out var problems, out var ready))
        {
            return problems.TryPickProblem<NotFoundProblem>(out _) ? new Contract.DeviceSetupsConfirmResponse.NotFound(problems.ToContract())
                : problems.TryPickProblem<WrongCodeProblem>(out _) ? new Contract.DeviceSetupsConfirmResponse.BadRequest(problems.ToContract())
                : new Contract.DeviceSetupsConfirmResponse.Conflict(problems.ToContract());
        }

        return ready.ToContract();
    }

    [GeneratedRegex("^[0-9]{6}$")]
    private static partial Regex CodePattern();
}

/// <summary>Cancels an open setup and closes its device's socket: 204, or 404 when none is open.</summary>
[OperationHandler]
public sealed class CancelDeviceSetupHandler(DeviceSetups setups) : Contract.IDeviceSetupsCancelHandler
{
    public Task<Contract.DeviceSetupsCancelResponse> HandleAsync(Contract.DeviceSetupsCancelRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.DeviceSetupsCancelResponse>(setups.Cancel(request.Id).TryPickProblems(out var problems)
            ? new Contract.DeviceSetupsCancelResponse.NotFound(problems.ToContract())
            : new Contract.DeviceSetupsCancelResponse.NoContent());
}

internal static class DeviceSetupProblems
{
    public static IReadOnlyList<Contract.Problem> NotFound(Olve.Utilities.Ids.Id<DeviceSetup> id)
    {
        ResultProblem[] problems = [new NotFoundProblem("Device setup '{0}' was not found.", id.Value.Value)];
        return problems.ToContract();
    }
}
