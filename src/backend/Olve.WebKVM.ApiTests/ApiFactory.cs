using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Olve.WebKVM.ApiTests;

/// <summary>
/// Hosts the API in-process: <see cref="ApiTarget"/>'s default target. Auth uses a symmetric
/// test signing key plus issuer/audience (the same settings a base-URL target is started with),
/// so tests mint their own JWTs (<see cref="TestTokens"/>).
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public static readonly TestTokens Tokens = new(
        SigningKey: "api-test-signing-key-that-is-long-enough-for-hs256",
        Issuer: "api-test",
        Audience: "api-test");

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

        // The one switch the press tests may press (ApiTarget.TestSwitchKey), on the InMemory driver.
        builder.UseSetting("Kvm:Driver", "InMemory");
        builder.UseSetting($"Kvm:Switches:{ApiTarget.TestSwitchKey}:Name", "API test switch");
        builder.UseSetting($"Kvm:Switches:{ApiTarget.TestSwitchKey}:Inputs", "4");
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
