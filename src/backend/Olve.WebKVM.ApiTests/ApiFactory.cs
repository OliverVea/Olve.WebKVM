using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Olve.WebKVM.ApiTests;

/// <summary>
/// Hosts the API in-process: <see cref="ApiTarget"/>'s default target, on the InMemory driver, or with
/// <paramref name="espHome"/> <see cref="EspHomeTarget"/>'s, on the ESPHome driver with <see cref="FakeXiao"/>'s
/// credentials (none with <paramref name="espHomeCredentials"/> false: <see cref="EspHomeWithoutCredentialsTarget"/>). Auth uses a symmetric test signing key plus issuer/audience (the same settings a base-URL target is
/// started with), so tests mint their own JWTs (<see cref="TestTokens"/>).
/// </summary>
public sealed class ApiFactory(bool espHome = false, bool espHomeCredentials = true) : WebApplicationFactory<Program>
{
    public static readonly TestTokens Tokens = new(
        SigningKey: "api-test-signing-key-that-is-long-enough-for-hs256",
        Issuer: "api-test",
        Audience: "api-test");

    /// <summary>The device firmware the in-process service ships (<c>Devices:FirmwareDirectory</c>).</summary>
    public const string FirmwareVersion = "9.9.9-test";

    /// <summary>The shipped image: 150 000 bytes, so a transfer takes several 64 KiB windows.</summary>
    public static readonly byte[] FirmwareImage = [.. Enumerable.Range(0, 150_000).Select(i => (byte)(i * 7 % 251))];

    // HostConfiguration clears the default configuration sources and reads appsettings*.json from
    // the content root. Point the content root at an empty directory so the deployed appsettings
    // (OTLP exporter, real OIDC authority) don't leak into the tests; these settings arrive as
    // command-line args, which HostConfiguration adds last and so take precedence.
    private readonly string _contentRoot = Directory.CreateTempSubdirectory("api-test-").FullName;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(_contentRoot);
        builder.UseSetting("Auth:SigningKey", Tokens.SigningKey);
        builder.UseSetting("Auth:Authority", Tokens.Issuer);
        builder.UseSetting("Auth:Audience", Tokens.Audience);

        // No hardware: the tests create the switches they press (TestSwitch), on fake XIAOs with the ESPHome driver.
        builder.UseSetting("Kvm:Driver", espHome ? "EspHome" : "InMemory");
        if (espHome && espHomeCredentials)
        {
            builder.UseSetting("Kvm:EspHome:Username", FakeXiao.Username);
            builder.UseSetting("Kvm:EspHome:Password", FakeXiao.Password);
        }

        builder.UseSetting("Devices:FirmwareDirectory", ShipFirmware());
    }

    private string ShipFirmware()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_contentRoot, "firmware")).FullName;
        File.WriteAllBytes(Path.Combine(directory, "firmware.bin"), FirmwareImage);
        File.WriteAllText(
            Path.Combine(directory, "firmware.json"),
            JsonSerializer.Serialize(new { version = FirmwareVersion, sha256 = Convert.ToHexStringLower(SHA256.HashData(FirmwareImage)) }));
        return directory;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try
        {
            Directory.Delete(_contentRoot, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover empty temp directory is harmless.
        }
    }
}
