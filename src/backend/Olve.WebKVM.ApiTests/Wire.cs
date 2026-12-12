using System.Net.Http.Json;
using System.Text.Json;

namespace Olve.WebKVM.ApiTests;

/// <summary>
/// The wire shapes the tests read and write. Deliberately hand-written rather than shared with the
/// service: a renamed or retyped field in the service must fail these tests, not silently follow.
/// </summary>
public sealed record AuthConfigBody(string? Authority, string? ClientId, string Scopes);

public sealed record ProblemBody(string Message);

/// <summary>A switch's <c>connection</c>: <c>esphome</c> with its address, or <c>device</c> with its device.</summary>
public sealed record ConnectionBody(string Kind, string? Address, Guid? DeviceId, string? Firmware, string? UpdateAvailable, bool? NeedsSetup);

public sealed record SwitchBody(Guid Id, string Key, string Name, int InputCount, ConnectionBody Connection, bool ReadsState, string State, int? ActiveInput);

public sealed record SetupDeviceBody(string Chip, string Firmware);

/// <summary>A device setup; <c>setupCode</c> and <c>linkHost</c> only as <c>POST /api/device-setups</c> answers it.</summary>
public sealed record DeviceSetupBody(
    Guid Id,
    string Key,
    string Name,
    int InputCount,
    bool ReadsState,
    Guid? SwitchId,
    string Status,
    DateTimeOffset ExpiresAt,
    SetupDeviceBody? Device,
    int AttemptsLeft,
    string? SetupCode,
    string? LinkHost);

public sealed record SwitchRemovedBody(Guid Id, string Key);

/// <summary><c>GET /api/switches/{id}/device</c>.</summary>
public sealed record DeviceStatusBody(bool Connected, string Firmware, DeviceBootBody? Boot, DeviceUpdateBody? Update);

public sealed record DeviceBootBody(
    string BootId,
    string ResetReason,
    DateTimeOffset ConnectedAt,
    string Slot,
    bool OnTrial,
    DateTimeOffset? TrialEndsAt,
    bool SafeMode,
    string? AppSha256,
    string? BootloaderSha256,
    uint? FreeHeapBytes,
    uint? MinFreeHeapBytes);

public sealed record DeviceUpdateBody(string Version, bool Hold, string Phase, string? Reason, DateTimeOffset StartedAt, DateTimeOffset ChangedAt);

public sealed record SwitchRequestReceiptBody(Guid RequestId);

public sealed record SwitchRequestBody(Guid RequestId, Guid SwitchId, int Input, string Status);

public static class Wire
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static async Task<T> ReadAsync<T>(this HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(Options))!;
    }

    /// <summary>Reads a failed response's <c>Problem[]</c> body.</summary>
    public static async Task<IReadOnlyList<ProblemBody>> ReadProblemsAsync(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<IReadOnlyList<ProblemBody>>(Options))!;

    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient client, string path, object body) =>
        client.PostAsJsonAsync(path, body, Options);
}
