using System.Net;
using System.Net.Http.Json;

namespace Olve.WebKVM.ApiTests;

// Input labels, the inputs' sources and the output's monitor on a switch, and its log. Safe against any target: every
// switch is a TestSwitch, deleted again, and none is pressed.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class SwitchInputTests(ApiTarget target)
{
    private static readonly string[] Sources = ["unknown", "none", "detected", "receiving"];
    private static readonly string[] Sinks = ["unknown", "none", "connected", "transmitting"];

    private static object Settings(string key, object? labels, int inputCount = 4) =>
        new { key, name = "API test switch", inputCount, connection = new { address = $"http://{key}.invalid" }, readsState = true, labels };

    private static IReadOnlyList<string> LabelsOf(SwitchSignalsBody body) => [.. body.Inputs.Select(i => $"{i.Input} {i.Label}")];

    [Test]
    public async Task Create_WithLabels_EachInputShowsItsLabelAndSource()
    {
        using var client = target.CreateAuthenticatedClient();
        var key = TestSwitch.NewKey();

        using var response = await client.PostJsonAsync("/api/switches", Settings(key, new[] { new { input = 2, label = "Laptop" }, new { input = 1, label = "Workstation" } }));
        await using var _ = new TestSwitch(client, await response.ReadAsync<SwitchBody>());
        using var got = await client.GetAsync($"/api/switches/{_.Id}");
        var body = await got.ReadAsync<SwitchSignalsBody>();

        await Assert.That(LabelsOf(body)).IsEquivalentTo(["1 Workstation", "2 Laptop", "3 ", "4 "], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var input in body.Inputs)
        {
            await Assert.That(Sources).Contains(input.Source);
        }

        await Assert.That(Sinks).Contains(body.Output);
    }

    [Test]
    public async Task Update_WithoutLabels_KeepsThem_AndAnEmptyListClearsThem()
    {
        using var client = target.CreateAuthenticatedClient();
        var key = TestSwitch.NewKey();
        using var response = await client.PostJsonAsync("/api/switches", Settings(key, new[] { new { input = 3, label = "Mini PC" } }));
        await using var kvm = new TestSwitch(client, await response.ReadAsync<SwitchBody>());

        using var kept = await client.PutAsJsonAsync($"/api/switches/{kvm.Id}", Settings(key, null), Wire.Options);
        using var fewer = await client.PutAsJsonAsync($"/api/switches/{kvm.Id}", Settings(key, null, inputCount: 2), Wire.Options);
        using var cleared = await client.PutAsJsonAsync($"/api/switches/{kvm.Id}", Settings(key, Array.Empty<object>()), Wire.Options);

        await Assert.That(LabelsOf(await kept.ReadAsync<SwitchSignalsBody>())).Contains("3 Mini PC");
        await Assert.That(LabelsOf(await fewer.ReadAsync<SwitchSignalsBody>())).IsEquivalentTo(["1 ", "2 "]);
        await Assert.That((await cleared.ReadAsync<SwitchSignalsBody>()).Inputs.All(i => i.Label is null)).IsTrue();
    }

    [Test]
    public async Task Create_ALabelForAnInputItDoesntHave_Returns400()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PostJsonAsync("/api/switches", Settings(TestSwitch.NewKey(), new[] { new { input = 5, label = "Five" } }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await response.ReadProblemsAsync()).Single().Message).IsEqualTo("'labels' names input 5; the switch has inputs 1 to 4.");
    }

    [Test]
    public async Task Log_IsWhatTheSwitchSent_AndAnUnknownCursorIsNotComplete()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);

        using var all = await client.GetAsync($"/api/switches/{kvm.Id}/log");
        using var unknown = await client.GetAsync($"/api/switches/{kvm.Id}/log?after=not-a-line");

        var log = await all.ReadAsync<SwitchLogBody>();
        await Assert.That(log.Complete).IsTrue();
        foreach (var line in log.Lines)
        {
            await Assert.That(line.Source is "serial" or "xiao").IsTrue();
        }

        await Assert.That((await unknown.ReadAsync<SwitchLogBody>()).Complete).IsFalse();
    }

    [Test]
    public async Task Log_UnknownSwitch_Returns404()
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.GetAsync($"/api/switches/{Guid.NewGuid()}/log");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }
}
