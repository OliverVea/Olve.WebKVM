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
/// Offers a device switch's device the firmware this service ships: 202; 404; 409 for an ESPHome switch, a device
/// that needs setup, no firmware shipped, the device on it already or an update under way; 503 while it isn't
/// connected.
/// </summary>
[OperationHandler]
public sealed class UpdateDeviceHandler(EntityStore<KvmSwitch> switches, EntityStore<Device> devices, ShippedFirmware firmware, DeviceHub hub)
    : Contract.ISwitchesUpdateDeviceHandler
{
    public Task<Contract.SwitchesUpdateDeviceResponse> HandleAsync(Contract.SwitchesUpdateDeviceRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Update(request.Id));

    private Contract.SwitchesUpdateDeviceResponse Update(Olve.Utilities.Ids.Id<KvmSwitch> switchId)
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
        else if (hub.Update(device.Id, image).TryPickProblems(out var problems))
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

internal static class DeviceCommands
{
    public static ResultProblem NotADevice(KvmSwitch kvmSwitch) =>
        new("Switch '{0}' is an ESPHome switch, not a device switch.", kvmSwitch.Key);
}
