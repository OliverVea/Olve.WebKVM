using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Olve.WebKVM.ApiTests;

// The HDMI signal on a switch and a machine's expected signal. Safe against any target: every switch is a TestSwitch
// and every machine a TestTargetSet, deleted again. No test switch's log tells a signal, so "use current" is refused.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class SignalTests(ApiTarget target)
{
    private static readonly object Fortress = new
    {
        resolution = new { width = 3840, height = 2160 },
        refreshHz = 120,
        colorFormat = "ycbcr444",
        colorDepth = 24,
        link = "frl",
        frlRate = 2,
        dsc = true,
    };

    private static object Settings(string name, Guid switchId, int input, object? expectedSignals) =>
        expectedSignals is null
            ? new { name, inputs = new[] { new { switchId, input } } }
            : new { name, inputs = new[] { new { switchId, input } }, expectedSignals };

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    [Test]
    public async Task ASwitch_HasASignalPerInput_AndTheOutputs_AllUnknown_AndNoCheck()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);

        using var got = await client.GetAsync($"/api/switches/{kvm.Id}");
        var body = await JsonAsync(got);

        await Assert.That(body.GetProperty("signalCheck").ValueKind).IsEqualTo(JsonValueKind.Null);
        foreach (var signal in body.GetProperty("inputs").EnumerateArray().Select(i => i.GetProperty("signal")).Append(body.GetProperty("outputSignal")))
        {
            await Assert.That(signal.EnumerateObject().Select(p => p.Name)).IsEquivalentTo(
                ["vic", "resolution", "refreshHz", "colorFormat", "colorDepth", "link", "frlRate", "dsc", "quantization", "dynamicRange"]);
            await Assert.That(signal.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.Null)).IsTrue();
        }
    }

    [Test]
    public async Task AnExpectedSignal_IsKept_ARenameKeepsIt_AndAnEmptyListClearsIt()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        var name = TestTargetSet.NewName();

        using var created = await client.PostJsonAsync("/api/machines", Settings(name, kvm.Id, 1, new[] { new { switchId = kvm.Id, signal = Fortress } }));
        var machine = await JsonAsync(created);
        var id = machine.GetProperty("id").GetGuid();
        await using var _ = new TestTargetSet(client, "machines", new TargetSetBody(id, name, [new SwitchTargetBody(kvm.Id, 1)]));
        using var renamed = await client.PutAsJsonAsync($"/api/machines/{id}", Settings(name + "-x", kvm.Id, 2, null), Wire.Options);
        using var cleared = await client.PutAsJsonAsync($"/api/machines/{id}", Settings(name, kvm.Id, 2, Array.Empty<object>()), Wire.Options);

        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var expected = machine.GetProperty("expectedSignals").EnumerateArray().Single();
        await Assert.That(expected.GetProperty("switchId").GetGuid()).IsEqualTo(kvm.Id);
        await Assert.That(expected.GetProperty("signal").GetProperty("colorFormat").GetString()).IsEqualTo("ycbcr444");
        await Assert.That(expected.GetProperty("signal").GetProperty("resolution").GetProperty("width").GetInt32()).IsEqualTo(3840);

        // Where the test switch connects (in process), it is on input 1 with no signal told: the check is pending.
        await Assert.That(machine.GetProperty("signalChecks").EnumerateArray().All(c => c.GetProperty("status").GetString() == "pending")).IsTrue();
        await Assert.That((await JsonAsync(renamed)).GetProperty("expectedSignals").GetArrayLength()).IsEqualTo(1);
        await Assert.That((await JsonAsync(cleared)).GetProperty("expectedSignals").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task AnExpectedSignal_OffTheMachinesSwitches_OrWithNoField_Returns400()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        await using var other = await TestSwitch.CreateAsync(client);

        using var offSwitch = await client.PostJsonAsync(
            "/api/machines",
            Settings(TestTargetSet.NewName(), kvm.Id, 1, new[] { new { switchId = other.Id, signal = Fortress } }));
        using var empty = await client.PostJsonAsync(
            "/api/machines",
            Settings(TestTargetSet.NewName(), kvm.Id, 1, new[] { new { switchId = kvm.Id, signal = new { } } }));
        using var twice = await client.PostJsonAsync(
            "/api/machines",
            Settings(TestTargetSet.NewName(), kvm.Id, 1, new[] { new { switchId = kvm.Id, signal = Fortress }, new { switchId = kvm.Id, signal = Fortress } }));

        await Assert.That(offSwitch.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await offSwitch.ReadProblemsAsync()).Single().Message).Contains("isn't in 'inputs'");
        await Assert.That(empty.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(twice.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task UseCurrentAsExpected_WithNoSignalShown_Returns409_AndAnUnknownMachine404()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        await using var machine = await TestTargetSet.CreateAsync(client, "machines", (kvm.Id, 1));

        using var refused = await client.PostAsync($"{machine.Path}/expected-signals/current", null);
        using var unknown = await client.PostAsync($"/api/machines/{Guid.NewGuid()}/expected-signals/current", null);

        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await refused.ReadProblemsAsync()).Single().Message).Contains("no switch the machine sits on shows its signal");
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }
}
