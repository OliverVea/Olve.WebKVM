using Olve.Utilities.Ids;

namespace Olve.WebKVM.Devices;

/// <summary>Who opens the device link, as its <c>Authorization</c> header says (<see cref="DeviceLinkAccess"/>).</summary>
public abstract record DeviceLinkCaller;

/// <summary>A device with its credential: <c>Authorization: Device &lt;credential&gt;</c>. It may be revoked.</summary>
public sealed record DeviceCaller(Device Device) : DeviceLinkCaller;

/// <summary>A device being set up: <c>Authorization: Setup &lt;setup code&gt;</c> of an open setup.</summary>
public sealed record SetupCaller(Id<DeviceSetup> SetupId) : DeviceLinkCaller;
