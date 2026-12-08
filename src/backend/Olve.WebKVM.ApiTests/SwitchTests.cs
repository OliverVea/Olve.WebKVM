using System.Net;

namespace Olve.WebKVM.ApiTests;

// These run against any target, live switches included, so none of them may press a button: every
// request names a switch id no target has, or fails validation before the handler.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class SwitchTests(ApiTarget target)
{
    private static readonly string[] States = ["starting", "on", "off", "unknown", "unavailable"];

    [Test]
    public async Task ListSwitches_Authenticated_ReturnsEachWithAState()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.GetAsync("/api/switches");

        var switches = await response.ReadAsync<IReadOnlyList<SwitchBody>>();
        foreach (var kvmSwitch in switches)
        {
            await Assert.That(States).Contains(kvmSwitch.State);
            await Assert.That(kvmSwitch.ActiveInput is null || kvmSwitch.State == "on").IsTrue();
        }
    }

    [Test]
    public async Task ListSwitches_Unauthenticated_Returns401()
    {
        using var client = target.CreateClient();

        using var response = await client.GetAsync("/api/switches");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task GetSwitch_UnknownId_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();
        var id = Guid.NewGuid();

        using var response = await client.GetAsync($"/api/switches/{id}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo($"Switch with id '{id}' was not found.");
    }

    [Test]
    public async Task RequestInput_UnknownSwitch_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();
        var id = Guid.NewGuid();

        using var response = await client.PostJsonAsync($"/api/switches/{id}/requests", new { input = 1 });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo($"Switch with id '{id}' was not found.");
    }

    [Test]
    public async Task RequestInput_InputBelowOne_Returns400()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PostJsonAsync($"/api/switches/{Guid.NewGuid()}/requests", new { input = 0 });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo("'input' must be at least 1.");
    }

    [Test]
    public async Task RequestInput_Unauthenticated_Returns401()
    {
        using var client = target.CreateClient();

        using var response = await client.PostJsonAsync($"/api/switches/{Guid.NewGuid()}/requests", new { input = 1 });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task GetSwitchRequest_UnknownId_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();
        var id = Guid.NewGuid();

        using var response = await client.GetAsync($"/api/switch-requests/{id}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo($"Switch request with id '{id}' was not found.");
    }
}
