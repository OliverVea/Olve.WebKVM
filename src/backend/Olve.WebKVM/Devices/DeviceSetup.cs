using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Devices;

/// <summary>
/// A device setup as <c>GET /api/device-setups/{id}</c> shows it: the switch it sets up, where it is and the device that
/// connected. Memory only. Its setup code and key exchange are kept apart (<see cref="DeviceSetups"/>), never here.
/// <see cref="SwitchId"/> is the switch to set up the device of, or once <see cref="DeviceSetupStatus.Ready"/> the
/// switch the device belongs to.
/// </summary>
public sealed record DeviceSetup(
    Id<DeviceSetup> Id,
    string Key,
    string Name,
    int InputCount,
    bool ReadsState,
    Id<KvmSwitch>? SwitchId,
    DeviceSetupStatus Status,
    DateTimeOffset ExpiresAt,
    SetupDeviceInfo? Device,
    int AttemptsLeft) : IHasId<Id<DeviceSetup>>
{
    /// <summary>Waiting for a device or its confirmation code: not yet ready, cancelled or expired.</summary>
    public bool IsOpen => Status is DeviceSetupStatus.Waiting or DeviceSetupStatus.Confirming;
}
