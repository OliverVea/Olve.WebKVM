namespace Olve.WebKVM.Devices;

/// <summary>The device that connected with a setup code, as its <c>hello</c> described it.</summary>
public sealed record SetupDeviceInfo(string Chip, string Firmware);
