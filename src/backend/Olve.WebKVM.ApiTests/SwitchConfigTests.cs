using System.Net;
using System.Net.Http.Json;

namespace Olve.WebKVM.ApiTests;

// Creating, replacing and removing switches. Safe against any target: every switch here is a TestSwitch (an
// apitest- key and an .invalid address), deleted again, and none is pressed.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class SwitchConfigTests(ApiTarget target)
{
    private static readonly string[] States = ["starting", "on", "off", "unknown", "unavailable"];

    [Test]
    public async Task Create_Returns201WithItsLocation_ThenGetAnswersIt()
    {
        using var client = target.CreateAuthenticatedClient();
        var key = TestSwitch.NewKey();

        using var response = await client.PostJsonAsync("/api/switches", TestSwitch.Settings(key, readsState: false));
        var created = await response.ReadAsync<SwitchBody>();
        await using var _ = new TestSwitch(client, created);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(response.Headers.Location?.OriginalString).IsEqualTo($"/api/switches/{created.Id}");
        await Assert.That(created.Key).IsEqualTo(key);
        await Assert.That(created.Connection).IsEqualTo(new ConnectionBody("esphome", $"http://{key}.invalid", null, null, null, null));
        await Assert.That(created.ReadsState).IsFalse();
        await Assert.That(States).Contains(created.State);
        using var got = await client.GetAsync($"/api/switches/{created.Id}");
        await Assert.That((await got.ReadAsync<SwitchBody>()).Key).IsEqualTo(key);
    }

    [Test]
    public async Task Create_TakenKey_Returns409()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var existing = await TestSwitch.CreateAsync(client);

        using var response = await client.PostJsonAsync("/api/switches", TestSwitch.Settings(existing.Key));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo($"Another switch has the key '{existing.Key}'.");
    }

    [Test]
    [Arguments("192.0.2.10")]
    [Arguments("http://192.0.2.10/events")]
    [Arguments("http://user:pass@192.0.2.10")]
    public async Task Create_NotAHostAndPort_Returns400(string address)
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PostJsonAsync("/api/switches",
            new { key = TestSwitch.NewKey(), name = "API test switch", inputCount = 4, connection = new { address }, readsState = true });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message)
            .IsEqualTo("'connection.address' must be an http or https URL with a host and an optional port only, e.g. http://192.0.2.10.");
    }

    [Test]
    public async Task Create_InputCountAboveFour_Returns400()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PostJsonAsync("/api/switches", TestSwitch.Settings(TestSwitch.NewKey(), inputCount: 5));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Create_SameIdempotencyKey_AnswersTheFirstAgain()
    {
        using var client = target.CreateAuthenticatedClient();
        var idempotencyKey = Guid.NewGuid().ToString();

        var first = await PostAsync(client, TestSwitch.Settings(TestSwitch.NewKey()), idempotencyKey);
        await using var _ = new TestSwitch(client, first);
        var again = await PostAsync(client, TestSwitch.Settings(TestSwitch.NewKey()), idempotencyKey);

        await Assert.That(again.Id).IsEqualTo(first.Id);
        await Assert.That(again.Key).IsEqualTo(first.Key);
    }

    [Test]
    public async Task Update_ReplacesTheConfiguration_KeepingTheId()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var testSwitch = await TestSwitch.CreateAsync(client);

        using var response = await client.PutAsJsonAsync(
            $"/api/switches/{testSwitch.Id}",
            TestSwitch.Settings(testSwitch.Key, name: "Renamed", inputCount: 2),
            Wire.Options);

        var updated = await response.ReadAsync<SwitchBody>();
        await Assert.That(updated.Id).IsEqualTo(testSwitch.Id);
        await Assert.That(updated.Name).IsEqualTo("Renamed");
        await Assert.That(updated.InputCount).IsEqualTo(2);
    }

    [Test]
    public async Task Update_WithoutAConnection_KeepsTheAddress()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var testSwitch = await TestSwitch.CreateAsync(client);

        using var response = await client.PutAsJsonAsync(
            $"/api/switches/{testSwitch.Id}",
            new { key = testSwitch.Key, name = "Renamed", inputCount = 4, readsState = true },
            Wire.Options);

        var updated = await response.ReadAsync<SwitchBody>();
        await Assert.That(updated.Name).IsEqualTo("Renamed");
        await Assert.That(updated.Connection.Address).IsEqualTo($"http://{testSwitch.Key}.invalid");
    }

    [Test]
    public async Task Update_UnknownId_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();
        var id = Guid.NewGuid();

        using var response = await client.PutAsJsonAsync($"/api/switches/{id}", TestSwitch.Settings(TestSwitch.NewKey()), Wire.Options);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo($"Switch with id '{id}' was not found.");
    }

    [Test]
    public async Task Delete_Returns204_ThenTheSwitchIsGone()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var testSwitch = await TestSwitch.CreateAsync(client);

        using var deleted = await client.DeleteAsync($"/api/switches/{testSwitch.Id}");
        using var again = await client.DeleteAsync($"/api/switches/{testSwitch.Id}");
        using var got = await client.GetAsync($"/api/switches/{testSwitch.Id}");

        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(got.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Create_Unauthenticated_Returns401()
    {
        using var client = target.CreateClient();

        using var response = await client.PostJsonAsync("/api/switches", TestSwitch.Settings(TestSwitch.NewKey()));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    private static async Task<SwitchBody> PostAsync(HttpClient client, object settings, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/switches") { Content = JsonContent.Create(settings, options: Wire.Options) };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        return await response.ReadAsync<SwitchBody>();
    }
}
