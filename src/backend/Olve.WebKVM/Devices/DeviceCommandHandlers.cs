using Olve.Results;
using Olve.TypeSpec;
using Olve.Utilities.Stores;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Devices;

/// <summary>Resets a device switch's device to setup: 202; 404; 409 for an ESPHome switch.</summary>
[OperationHandler]
public sealed class ResetDeviceHandler(EntityStore<KvmSwitch> switches, DeviceHub devices) : Contract.ISwitchesResetDeviceHandler
{
    public Task<Contract.SwitchesResetDeviceResponse> HandleAsync(Contract.SwitchesResetDeviceRequest request, CancellationToken cancellationToken)
    {
        if (!switches.TryGet(request.Id, out var kvmSwitch) || kvmSwitch is null)
        {
            return Task.FromResult<Contract.SwitchesResetDeviceResponse>(new Contract.SwitchesResetDeviceResponse.NotFound(SwitchMapping.NotFound(request.Id)));
        }

        if (kvmSwitch.Connection is not DeviceConnection connection)
        {
            ResultProblem[] problems = [DeviceCommands.NotADevice(kvmSwitch)];
            return Task.FromResult<Contract.SwitchesResetDeviceResponse>(new Contract.SwitchesResetDeviceResponse.Conflict(problems.ToContract()));
        }

        devices.Revoke(connection.DeviceId);
        return Task.FromResult<Contract.SwitchesResetDeviceResponse>(new Contract.SwitchesResetDeviceResponse.Accepted());
    }
}

/// <summary>
/// Offers a device switch's device the firmware this service ships, confirmed once it is back unless <c>hold</c>: 202;
/// 404; 409 for an ESPHome switch, a device that needs setup, no firmware shipped, the device on it already, an update
/// under way or an image on trial; 503 while it isn't connected.
/// </summary>
[OperationHandler]
public sealed class UpdateDeviceHandler(EntityStore<KvmSwitch> switches, EntityStore<Device> devices, ShippedFirmware firmware, DeviceHub hub)
    : Contract.ISwitchesUpdateDeviceHandler
{
    public Task<Contract.SwitchesUpdateDeviceResponse> HandleAsync(Contract.SwitchesUpdateDeviceRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Update(request.Id, request.Hold ?? false));

    private Contract.SwitchesUpdateDeviceResponse Update(Olve.Utilities.Ids.Id<KvmSwitch> switchId, bool hold)
    {
        if (!switches.TryGet(switchId, out var kvmSwitch) || kvmSwitch is null)
        {
            return new Contract.SwitchesUpdateDeviceResponse.NotFound(SwitchMapping.NotFound(switchId));
        }

        ResultProblem? conflict = null;
        if (kvmSwitch.Connection is not DeviceConnection connection)
        {
            conflict = DeviceCommands.NotADevice(kvmSwitch);
        }
        else if (!devices.TryGet(connection.DeviceId, out var device) || device is null || device.IsRevoked)
        {
            conflict = new ResultProblem("The device of switch '{0}' needs setup first.", kvmSwitch.Key);
        }
        else if (firmware.Image is not { } image)
        {
            conflict = new ResultProblem("This service ships no device firmware.");
        }
        else if (device.Firmware == image.Version)
        {
            conflict = new ResultProblem("The device of switch '{0}' runs firmware {1} already.", kvmSwitch.Key, image.Version);
        }
        else if (hub.Update(device.Id, image, hold).TryPickProblems(out var problems))
        {
            return problems.Any(p => p.Tags.Contains("xiao-unreachable"))
                ? new Contract.SwitchesUpdateDeviceResponse.ServiceUnavailable(problems.ToContract())
                : new Contract.SwitchesUpdateDeviceResponse.Conflict(problems.ToContract());
        }

        if (conflict is not null)
        {
            ResultProblem[] problems = [conflict];
            return new Contract.SwitchesUpdateDeviceResponse.Conflict(problems.ToContract());
        }

        return new Contract.SwitchesUpdateDeviceResponse.Accepted();
    }
}

/// <summary>Keeps the image a device switch's device runs on trial: 202; 404; 409 for an ESPHome switch or an image not on trial; 503 while it isn't connected.</summary>
[OperationHandler]
public sealed class ConfirmDeviceHandler(EntityStore<KvmSwitch> switches, EntityStore<Device> devices, DeviceHub hub)
    : Contract.ISwitchesConfirmDeviceHandler
{
    public async Task<Contract.SwitchesConfirmDeviceResponse> HandleAsync(Contract.SwitchesConfirmDeviceRequest request, CancellationToken cancellationToken)
    {
        if (!switches.TryGet(request.Id, out var kvmSwitch) || kvmSwitch is null)
        {
            return new Contract.SwitchesConfirmDeviceResponse.NotFound(SwitchMapping.NotFound(request.Id));
        }

        var result = DeviceCommands.DeviceOf(kvmSwitch, devices).TryPickProblems(out var conflict, out var device)
            ? conflict
            : await hub.ConfirmAsync(device.Id, cancellationToken);
        if (!result.TryPickProblems(out var problems))
        {
            return new Contract.SwitchesConfirmDeviceResponse.Accepted();
        }

        return DeviceCommands.Unreachable(problems)
            ? new Contract.SwitchesConfirmDeviceResponse.ServiceUnavailable(problems.ToContract())
            : new Contract.SwitchesConfirmDeviceResponse.Conflict(problems.ToContract());
    }
}

/// <summary>Drops the image a device switch's device runs on trial: 202; 404; 409 for an ESPHome switch or an image not on trial; 503 while it isn't connected.</summary>
[OperationHandler]
public sealed class RejectDeviceHandler(EntityStore<KvmSwitch> switches, EntityStore<Device> devices, DeviceHub hub)
    : Contract.ISwitchesRejectDeviceHandler
{
    public async Task<Contract.SwitchesRejectDeviceResponse> HandleAsync(Contract.SwitchesRejectDeviceRequest request, CancellationToken cancellationToken)
    {
        if (!switches.TryGet(request.Id, out var kvmSwitch) || kvmSwitch is null)
        {
            return new Contract.SwitchesRejectDeviceResponse.NotFound(SwitchMapping.NotFound(request.Id));
        }

        var result = DeviceCommands.DeviceOf(kvmSwitch, devices).TryPickProblems(out var conflict, out var device)
            ? conflict
            : await hub.RejectAsync(device.Id, cancellationToken);
        if (!result.TryPickProblems(out var problems))
        {
            return new Contract.SwitchesRejectDeviceResponse.Accepted();
        }

        return DeviceCommands.Unreachable(problems)
            ? new Contract.SwitchesRejectDeviceResponse.ServiceUnavailable(problems.ToContract())
            : new Contract.SwitchesRejectDeviceResponse.Conflict(problems.ToContract());
    }
}

/// <summary>A device switch's device as the service sees it now: 200; 404; 409 for an ESPHome switch or a device that needs setup.</summary>
[OperationHandler]
public sealed class GetDeviceHandler(EntityStore<KvmSwitch> switches, EntityStore<Device> devices, DeviceHub hub)
    : Contract.ISwitchesGetDeviceHandler
{
    public Task<Contract.SwitchesGetDeviceResponse> HandleAsync(Contract.SwitchesGetDeviceRequest request, CancellationToken cancellationToken)
    {
        if (!switches.TryGet(request.Id, out var kvmSwitch) || kvmSwitch is null)
        {
            return Task.FromResult<Contract.SwitchesGetDeviceResponse>(new Contract.SwitchesGetDeviceResponse.NotFound(SwitchMapping.NotFound(request.Id)));
        }

        if (DeviceCommands.DeviceOf(kvmSwitch, devices).TryPickProblems(out var problems, out var device))
        {
            return Task.FromResult<Contract.SwitchesGetDeviceResponse>(new Contract.SwitchesGetDeviceResponse.Conflict(problems.ToContract()));
        }

        return Task.FromResult<Contract.SwitchesGetDeviceResponse>(hub.Status(device));
    }
}

internal static class DeviceCommands
{
    public static ResultProblem NotADevice(KvmSwitch kvmSwitch) =>
        new("Switch '{0}' is an ESPHome switch, not a device switch.", kvmSwitch.Key);

    /// <summary>The switch's device: a problem for an ESPHome switch, or a device that needs setup.</summary>
    public static Result<Device> DeviceOf(KvmSwitch kvmSwitch, EntityStore<Device> devices)
    {
        if (kvmSwitch.Connection is not DeviceConnection connection)
        {
            return NotADevice(kvmSwitch);
        }

        if (!devices.TryGet(connection.DeviceId, out var device) || device is null || device.IsRevoked)
        {
            return new ResultProblem("The device of switch '{0}' needs setup first.", kvmSwitch.Key);
        }

        return device;
    }

    public static bool Unreachable(IEnumerable<ResultProblem> problems) => problems.Any(p => p.Tags.Contains("xiao-unreachable"));
}
