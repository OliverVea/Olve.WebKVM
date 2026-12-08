using System.Net;

namespace Olve.WebKVM.ApiTests;

// Like SwitchTests, these never switch anything: they only name profiles and switches no target has,
// so nothing is created and nothing is applied.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class ProfileTests(ApiTarget target)
{
    [Test]
    public async Task ListProfiles_Authenticated_Returns200()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.GetAsync("/api/profiles");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task CreateProfile_UnknownSwitch_Returns400()
    {
        using var client = target.CreateAuthenticatedClient();
        var switchId = Guid.NewGuid();

        using var response = await client.PostJsonAsync("/api/profiles", new { name = "Work", inputs = new[] { new { switchId, input = 1 } } });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo($"Switch '{switchId}' does not exist.");
    }

    [Test]
    public async Task CreateProfile_NoInputs_Returns400()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PostJsonAsync("/api/profiles", new { name = "Work", inputs = Array.Empty<object>() });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo("'inputs' must have at least 1 item.");
    }

    [Test]
    public async Task GetProfile_UnknownId_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();
        var id = Guid.NewGuid();

        using var response = await client.GetAsync($"/api/profiles/{id}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var problems = await response.ReadProblemsAsync();
        await Assert.That(problems.Single().Message).IsEqualTo($"Profile with id '{id}' was not found.");
    }

    [Test]
    public async Task ApplyProfile_UnknownId_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PostAsync($"/api/profiles/{Guid.NewGuid()}/apply", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task DeleteProfile_UnknownId_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.DeleteAsync($"/api/profiles/{Guid.NewGuid()}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }
}
