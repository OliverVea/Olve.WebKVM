using System.Net.Http.Headers;
using System.Net.WebSockets;
using TUnit.Core.Interfaces;

namespace Olve.WebKVM.ApiTests;

/// <summary>
/// The server the API tests talk to. One suite, two targets:
/// <list type="bullet">
///   <item>default: in-process (<see cref="ApiFactory"/>); what <c>dotnet test</c> and the pipeline's
///   <c>check</c> step run.</item>
///   <item>base-URL mode: when <c>API_BASE_URL</c> is set, any running server (a local
///   <c>dotnet run</c>, the Docker image or the AOT binary via <c>tools/api-image.sh</c>, live beta via
///   <c>beta-test</c>). Authenticated tests use <c>API_TOKEN</c> as the bearer token when set (beta:
///   its machine token), else mint one with the server's <c>API_SIGNING_KEY</c>,
///   <c>API_ISSUER</c> and <c>API_AUDIENCE</c>; with neither, tests that need a token are skipped.</item>
/// </list>
/// <see cref="EspHomeTarget"/> is the same with the service on the ESPHome driver.
/// </summary>
public class ApiTarget : IAsyncInitializer, IAsyncDisposable
{
    public const string BaseUrlVariable = "API_BASE_URL";
    public const string SigningKeyVariable = "API_SIGNING_KEY";
    public const string IssuerVariable = "API_ISSUER";
    public const string AudienceVariable = "API_AUDIENCE";
    public const string TokenVariable = "API_TOKEN";
    public const string MayPressVariable = "API_MAY_PRESS";
    public const string FakeDevicesVariable = "API_FAKE_DEVICES";
    public const string ShippedFirmwareVariable = "API_SHIPPED_FIRMWARE";
    public const string EspHomeBaseUrlVariable = "API_ESPHOME_BASE_URL";

    /// <summary>The device link's subprotocol.</summary>
    public const string DeviceSubProtocol = "webkvm-device.1";

    /// <summary>The key prefix of the switches the tests create (<see cref="TestSwitch"/>) and delete again.</summary>
    public const string TestSwitchKeyPrefix = "apitest-";

    private readonly bool _espHome;
    private readonly bool _espHomeCredentials;
    private readonly Uri? _baseUrl;
    private readonly string? _token = Environment.GetEnvironmentVariable(BaseUrlVariable) is { Length: > 0 }
        && Environment.GetEnvironmentVariable(TokenVariable) is { Length: > 0 } token ? token : null;
    private readonly Lock _clients = new();
    private ApiFactory? _factory;

    public ApiTarget()
        : this(espHome: false)
    {
    }

    /// <param name="espHome">The service on the ESPHome driver: in process, or at <c>API_ESPHOME_BASE_URL</c>.</param>
    /// <param name="espHomeCredentials">In process, whether that service has <c>Kvm:EspHome</c> credentials.</param>
    protected ApiTarget(bool espHome, bool espHomeCredentials = true)
    {
        _espHome = espHome;
        _espHomeCredentials = espHomeCredentials;
        var variable = espHome ? EspHomeBaseUrlVariable : BaseUrlVariable;
        _baseUrl = Environment.GetEnvironmentVariable(variable) is { Length: > 0 } url ? new Uri(url) : null;
    }

    public bool IsInProcess { get; } = Environment.GetEnvironmentVariable(BaseUrlVariable) is not { Length: > 0 };

    /// <summary>Whether there is a server to test: in process, or at the base URL.</summary>
    public bool IsAvailable => IsInProcess || _baseUrl is not null;

    /// <summary>
    /// Whether tests may press the switches they created: in process, or when the target opts in with
    /// <c>API_MAY_PRESS=1</c> because it drives no hardware (the InMemory driver, as <c>tools/api-image.sh</c> runs it).
    /// </summary>
    public bool MayPress => IsInProcess || Environment.GetEnvironmentVariable(MayPressVariable) == "1";

    /// <summary>
    /// Whether tests may set up fake devices (<see cref="FakeDevice"/>) on the device link: in process, or when the target
    /// opts in with <c>API_FAKE_DEVICES=1</c> (<c>tools/api-image.sh</c>, and <c>beta-test</c> on beta's in-cluster
    /// Service). A setup and its switch exist only for the test.
    /// </summary>
    public bool FakeDevices => IsInProcess || Environment.GetEnvironmentVariable(FakeDevicesVariable) == "1";

    /// <summary>
    /// The firmware version the service ships (<c>Devices:FirmwareDirectory</c>): the test image in process; at a base
    /// URL, <c>API_SHIPPED_FIRMWARE</c> (<c>beta-test</c> sets it from <c>firmware-build</c>), or null when it ships none.
    /// </summary>
    public string? ShippedFirmware { get; } = Environment.GetEnvironmentVariable(BaseUrlVariable) is not { Length: > 0 }
        ? ApiFactory.FirmwareVersion
        : Environment.GetEnvironmentVariable(ShippedFirmwareVariable) is { Length: > 0 } version ? version : null;

    /// <summary>The token settings, or null in base-URL mode when the environment doesn't provide them.</summary>
    public TestTokens? Tokens { get; } = Environment.GetEnvironmentVariable(BaseUrlVariable) is { Length: > 0 }
        ? FromEnvironment()
        : ApiFactory.Tokens;

    public async Task InitializeAsync()
    {
        if (IsInProcess)
        {
            _factory = new ApiFactory(_espHome, _espHomeCredentials);
            _ = _factory.Server; // start now, so host failures surface in setup, not in the first test
            return;
        }

        if (_baseUrl is null)
        {
            return; // nothing to test: the tests skip (IsAvailable)
        }

        // Fail fast (and clearly) if nothing is listening.
        using var client = CreateClient();
        using var health = await client.GetAsync("/health");
        health.EnsureSuccessStatusCode();
    }

    /// <remarks>
    /// One at a time: the factory records its clients in a plain list (to dispose them with it), and
    /// tests creating clients in parallel could corrupt it.
    /// </remarks>
    public HttpClient CreateClient()
    {
        if (!IsInProcess)
        {
            return new HttpClient { BaseAddress = _baseUrl };
        }

        lock (_clients)
        {
            return _factory!.CreateClient();
        }
    }

    /// <summary>A client with a valid bearer token; skips the calling test if there is none.</summary>
    public HttpClient CreateAuthenticatedClient()
    {
        Skip.When(_token is null && Tokens is null,
            $"Needs {TokenVariable}, or {SigningKeyVariable}, {IssuerVariable} and {AudienceVariable} (the target's Auth settings) to mint a token.");

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token ?? Tokens!.Mint());
        return client;
    }

    /// <summary>Opens the device link with <paramref name="authorization"/>; throws when the upgrade is refused.</summary>
    public async Task<WebSocket> ConnectDeviceAsync(string authorization, CancellationToken cancellationToken, bool withSubProtocol = true)
    {
        if (IsInProcess)
        {
            var client = _factory!.Server.CreateWebSocketClient();
            client.ConfigureRequest = request => request.Headers.Authorization = authorization;
            if (withSubProtocol)
            {
                client.SubProtocols.Add(DeviceSubProtocol);
            }

            return await client.ConnectAsync(new Uri(_factory.Server.BaseAddress, "device/link"), cancellationToken);
        }

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", authorization);
        if (withSubProtocol)
        {
            socket.Options.AddSubProtocol(DeviceSubProtocol);
        }

        var link = new UriBuilder(new Uri(_baseUrl!, "/device/link")) { Scheme = _baseUrl!.Scheme == "https" ? "wss" : "ws" };
        await socket.ConnectAsync(link.Uri, cancellationToken);
        return socket;
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    private static TestTokens? FromEnvironment() =>
        (Environment.GetEnvironmentVariable(SigningKeyVariable),
         Environment.GetEnvironmentVariable(IssuerVariable),
         Environment.GetEnvironmentVariable(AudienceVariable)) is ({ Length: > 0 } key, { Length: > 0 } issuer, { Length: > 0 } audience)
            ? new TestTokens(key, issuer, audience)
            : null;
}
