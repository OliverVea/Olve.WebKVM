using System.Net;

namespace Olve.WebKVM.ApiTests;

// These run against any target, live switches included, so none of them may press a button: every
// request names a switch id no target has, or fails validation before the handler.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class SwitchTests(ApiTarget target)
{
    [Test]
    public async Task ListSwitches_Authenticated_Returns200()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.GetAsync("/api/switches");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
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
    public async Task SetActiveInput_UnknownId_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PutJsonAsync($"/api/switches/{Guid.NewGuid()}/active-input", new { input = 1 });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments(0, "'input' must be at least 1.")]
    [Arguments(5, "'input' cannot exceed 4.")]
    public async Task SetActiveInput_InputOutOfRange_Returns400(int input, string message)
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PutJsonAsync($"/api/switches/{Guid.NewGuid()}/active-input", new { input });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo(message);
    }
}
