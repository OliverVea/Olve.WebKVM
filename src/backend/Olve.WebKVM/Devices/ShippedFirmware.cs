using System.Security.Cryptography;
using System.Text.Json;

namespace Olve.WebKVM.Devices;

/// <summary>
/// The firmware this service ships for its devices, read once at startup from <see cref="DeviceSettings.FirmwareDirectory"/>:
/// <c>firmware.bin</c> and <c>firmware.json</c> (<c>{"version": "…", "sha256": "…"}</c>, the hex SHA-256 of the image).
/// No folder means no firmware to offer; an image that doesn't match its SHA-256 is refused and logged.
/// </summary>
public sealed class ShippedFirmware
{
    public const string ImageFile = "firmware.bin";
    public const string ManifestFile = "firmware.json";

    public ShippedFirmware(DeviceSettings settings, ILogger<ShippedFirmware> logger)
    {
        var manifest = Path.Combine(settings.FirmwareDirectory, ManifestFile);
        var image = Path.Combine(settings.FirmwareDirectory, ImageFile);
        if (!File.Exists(manifest) || !File.Exists(image))
        {
            return;
        }

        using var json = JsonDocument.Parse(File.ReadAllBytes(manifest));
        var version = json.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        var sha256 = json.RootElement.TryGetProperty("sha256", out var s) ? s.GetString() : null;
        var bytes = File.ReadAllBytes(image);
        if (string.IsNullOrEmpty(version) || sha256 is null
            || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), sha256, StringComparison.Ordinal))
        {
            logger.LogError("The firmware in {Directory} doesn't match its {Manifest} (version and SHA-256): none is offered.", settings.FirmwareDirectory, ManifestFile);
            return;
        }

        Image = new FirmwareImage(version, sha256, bytes);
        logger.LogInformation("Shipping device firmware {Version} ({Size} bytes).", version, bytes.Length);
    }

    /// <summary>The image, or null when this service ships none.</summary>
    public FirmwareImage? Image { get; }

    /// <summary>The shipped version when a device on <paramref name="firmware"/> runs another; null otherwise.</summary>
    public string? Offers(string firmware) => Image is { } image && image.Version != firmware ? image.Version : null;
}
