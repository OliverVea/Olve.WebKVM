namespace Olve.WebKVM.Devices;

/// <summary>A firmware image a device can be offered: its version, its SHA-256 (hex) and its bytes.</summary>
public sealed record FirmwareImage(string Version, string Sha256, byte[] Bytes);
