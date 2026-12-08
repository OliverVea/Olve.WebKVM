namespace Olve.WebKVM.Devices;

/// <summary>
/// The <c>Devices</c> configuration, none of it secret: the link host the Add device page shows (<c>Devices:LinkHost</c>;
/// unset, the host the setup was created through), how long a setup code lives (<c>Devices:SetupCodeLifetime</c>, 30
/// minutes) and the folder with the firmware this service ships (<c>Devices:FirmwareDirectory</c>, <c>firmware</c>
/// next to the app; <see cref="ShippedFirmware"/>).
/// </summary>
public sealed record DeviceSettings(string? LinkHost, TimeSpan SetupCodeLifetime, string FirmwareDirectory)
{
    public static DeviceSettings Read(IConfiguration configuration) =>
        new(
            configuration["Devices:LinkHost"] is { Length: > 0 } host ? host : null,
            configuration.GetValue("Devices:SetupCodeLifetime", TimeSpan.FromMinutes(30)),
            Path.GetFullPath(configuration["Devices:FirmwareDirectory"] ?? "firmware", AppContext.BaseDirectory));
}
