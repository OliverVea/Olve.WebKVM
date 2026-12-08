using System.Net.Http.Json;
using System.Text.Json;

namespace Olve.WebKVM.ApiTests;

/// <summary>
/// The wire shapes the tests read and write. Deliberately hand-written rather than shared with the
/// service: a renamed or retyped field in the service must fail these tests, not silently follow.
/// </summary>
public sealed record MessageBody(Guid Id, string Text);

public sealed record MessagePageBody(IReadOnlyList<MessageBody> Items, int TotalCount);

public sealed record AuthConfigBody(string? Authority, string? ClientId, string Scopes);

public sealed record ProblemBody(string Message);

public sealed record SwitchBody(Guid Id, string Key, string Name, int InputCount, string State, int? ActiveInput);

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

    public static Task<HttpResponseMessage> PutJsonAsync(this HttpClient client, string path, object body) =>
        client.PutAsJsonAsync(path, body, Options);
}
