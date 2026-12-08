using System.Net;

namespace Olve.WebKVM.ApiTests;

/// <summary>
/// A switch a test created through <c>POST /api/switches</c> and deletes again when disposed. Its key starts with
/// <see cref="ApiTarget.TestSwitchKeyPrefix"/> and its address is an <c>.invalid</c> host, which never resolves: on a
/// target that drives XIAOs it stays unavailable and can't press anything.
/// </summary>
public sealed class TestSwitch(HttpClient client, SwitchBody created) : IAsyncDisposable
{
    public SwitchBody Created { get; } = created;

    public Guid Id => Created.Id;

    public string Key => Created.Key;

    /// <summary>A key no other test uses.</summary>
    public static string NewKey() => ApiTarget.TestSwitchKeyPrefix + Guid.NewGuid().ToString("N")[..12];

    public static object Settings(string key, string name = "API test switch", int inputCount = 4, bool readsState = true) =>
        new { key, name, inputCount, connection = new { address = $"http://{key}.invalid" }, readsState };

    public static async Task<TestSwitch> CreateAsync(HttpClient client, bool readsState = true)
    {
        using var response = await client.PostJsonAsync("/api/switches", Settings(NewKey(), readsState: readsState));
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new InvalidOperationException($"Creating a test switch answered {(int)response.StatusCode}.");
        }

        return new TestSwitch(client, await response.ReadAsync<SwitchBody>());
    }

    public async ValueTask DisposeAsync()
    {
        // Best effort: a test that deleted it already gets 404 here.
        using var _ = await client.DeleteAsync($"/api/switches/{Id}");
    }
}
