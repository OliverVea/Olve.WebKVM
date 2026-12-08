namespace Olve.WebKVM.Devices;

/// <summary>Where a <see cref="DeviceSetup"/> is; the contract's <c>DeviceSetupStatus</c> describes each.</summary>
public enum DeviceSetupStatus
{
    Waiting,
    Confirming,
    Ready,
    Cancelled,
    Expired,
}
