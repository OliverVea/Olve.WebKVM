namespace Olve.WebKVM.Devices;

/// <summary>
/// What a device switch's <c>connection</c> shows of its device: the firmware it last reported, the firmware this
/// service ships when that differs, and whether the device was reset to setup (revoked).
/// </summary>
public sealed record DeviceView(string Firmware, string? UpdateAvailable, bool NeedsSetup);
