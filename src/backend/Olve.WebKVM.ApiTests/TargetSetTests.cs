using System.Net;
using System.Net.Http.Json;

namespace Olve.WebKVM.ApiTests;

// Machines and profiles share their shape and rules. Safe against any target: every switch is a TestSwitch, every
// machine and profile is a TestTargetSet, all deleted again; only the in-process or MayPress target presses.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class TargetSetTests(ApiTarget target)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    [Test]
    [Arguments("machines")]
    [Arguments("profiles")]
    public async Task Create_Returns201WithItsLocation_ThenGetListAndPutAnswerIt(string kind)
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        var name = TestTargetSet.NewName();

        using var response = await client.PostJsonAsync($"/api/{kind}", TestTargetSet.Settings(name, (kvm.Id, 2)));
        var created = await response.ReadAsync<TargetSetBody>();
        await using var _ = new TestTargetSet(client, kind, created);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(response.Headers.Location?.OriginalString).IsEqualTo($"/api/{kind}/{created.Id}");
        await Assert.That(created.Inputs).IsEquivalentTo([new SwitchTargetBody(kvm.Id, 2)]);
        using var listed = await client.GetAsync($"/api/{kind}");
        await Assert.That((await listed.ReadAsync<IReadOnlyList<TargetSetBody>>()).Select(s => s.Id)).Contains(created.Id);
        using var put = await client.PutAsJsonAsync($"/api/{kind}/{created.Id}", TestTargetSet.Settings(name, (kvm.Id, 4)), Wire.Options);
        await Assert.That((await put.ReadAsync<TargetSetBody>()).Inputs.Single().Input).IsEqualTo(4);
        using var got = await client.GetAsync($"/api/{kind}/{created.Id}");
        await Assert.That((await got.ReadAsync<TargetSetBody>()).Inputs.Single().Input).IsEqualTo(4);
    }

    [Test]
    [Arguments("machines", "machine")]
    [Arguments("profiles", "profile")]
    public async Task Create_ANameTakenWhateverTheCase_Returns409(string kind, string noun)
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        await using var existing = await TestTargetSet.CreateAsync(client, kind, (kvm.Id, 1));
        var name = existing.Created.Name.ToUpperInvariant();

        using var response = await client.PostJsonAsync($"/api/{kind}", TestTargetSet.Settings(name, (kvm.Id, 2)));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await response.ReadProblemsAsync()).Single().Message).IsEqualTo($"Another {noun} has the name '{name}'.");
    }

    [Test]
    [Arguments("machines")]
    [Arguments("profiles")]
    public async Task Create_AnUnknownSwitch_Returns404_AndABadInput400(string kind)
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        var unknown = Guid.NewGuid();

        using var notFound = await client.PostJsonAsync($"/api/{kind}", TestTargetSet.Settings(TestTargetSet.NewName(), (unknown, 1)));
        using var outOfRange = await client.PostJsonAsync($"/api/{kind}", TestTargetSet.Settings(TestTargetSet.NewName(), (kvm.Id, 5)));
        using var twice = await client.PostJsonAsync($"/api/{kind}", TestTargetSet.Settings(TestTargetSet.NewName(), (kvm.Id, 1), (kvm.Id, 2)));
        using var none = await client.PostJsonAsync($"/api/{kind}", TestTargetSet.Settings(TestTargetSet.NewName()));

        await Assert.That(notFound.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await notFound.ReadProblemsAsync()).Single().Message).IsEqualTo($"Switch with id '{unknown}' was not found.");
        await Assert.That(outOfRange.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(twice.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(none.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Create_ARetryWithTheKey_AnswersTheFirstAnswer()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        var key = Guid.NewGuid().ToString("N");

        using var first = new HttpRequestMessage(HttpMethod.Post, "/api/machines")
        {
            Content = JsonContent.Create(TestTargetSet.Settings(TestTargetSet.NewName(), (kvm.Id, 1)), options: Wire.Options),
            Headers = { { "Idempotency-Key", key } },
        };
        using var again = new HttpRequestMessage(HttpMethod.Post, "/api/machines")
        {
            Content = JsonContent.Create(TestTargetSet.Settings(TestTargetSet.NewName(), (kvm.Id, 2)), options: Wire.Options),
            Headers = { { "Idempotency-Key", key } },
        };
        using var firstResponse = await client.SendAsync(first);
        var created = await firstResponse.ReadAsync<TargetSetBody>();
        await using var _ = new TestTargetSet(client, "machines", created);
        using var againResponse = await client.SendAsync(again);

        await Assert.That(againResponse.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That((await againResponse.ReadAsync<TargetSetBody>()).Id).IsEqualTo(created.Id);
    }

    [Test]
    [Arguments("machines")]
    [Arguments("profiles")]
    public async Task Delete_Returns204_ThenGetAndARepeat404(string kind)
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        await using var set = await TestTargetSet.CreateAsync(client, kind, (kvm.Id, 1));

        using var deleted = await client.DeleteAsync(set.Path);
        using var got = await client.GetAsync(set.Path);
        using var repeat = await client.DeleteAsync(set.Path);

        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(got.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(repeat.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments("machines")]
    [Arguments("profiles")]
    public async Task SwitchRemoved_IsDroppedFromIt(string kind)
    {
        using var client = target.CreateAuthenticatedClient();
        await using var kept = await TestSwitch.CreateAsync(client);
        var removed = await TestSwitch.CreateAsync(client);
        await using var set = await TestTargetSet.CreateAsync(client, kind, (kept.Id, 1), (removed.Id, 2));

        await removed.DisposeAsync();

        using var got = await client.GetAsync(set.Path);
        await Assert.That((await got.ReadAsync<TargetSetBody>()).Inputs).IsEquivalentTo([new SwitchTargetBody(kept.Id, 1)]);
    }

    [Test]
    [Arguments("machines")]
    [Arguments("profiles")]
    public async Task Request_UnknownId_Returns404(string kind)
    {
        using var client = target.CreateAuthenticatedClient();

        using var response = await client.PostAsync($"/api/{kind}/{Guid.NewGuid()}/requests", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments("machines")]
    [Arguments("profiles")]
    public async Task Request_AnUnreachableSwitch_Returns503_AndAsksNone(string kind)
    {
        Skip.When(target.MayPress, "Every switch connects on this target.");
        using var client = target.CreateAuthenticatedClient();
        await using var kvm = await TestSwitch.CreateAsync(client);
        await using var set = await TestTargetSet.CreateAsync(client, kind, (kvm.Id, 2));

        using var response = await client.PostAsync($"{set.Path}/requests", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That((await response.ReadProblemsAsync()).Single().Message).Contains(kvm.Key);
    }

    [Test]
    [Arguments("machines")]
    [Arguments("profiles")]
    public async Task Request_EverySwitchOn_Returns202_WithARequestPerSwitch_ThatEndsDone(string kind)
    {
        Skip.Unless(target.MayPress, $"Presses a switch: runs in process, or with {ApiTarget.MayPressVariable}=1.");
        using var client = target.CreateAuthenticatedClient();
        await using var first = await TestSwitch.CreateAsync(client);
        await using var second = await TestSwitch.CreateAsync(client);
        await using var set = await TestTargetSet.CreateAsync(client, kind, (first.Id, 2), (second.Id, 3));
        using var timeout = new CancellationTokenSource(Deadline);
        await WaitUntilOnAsync(client, first.Id, timeout.Token);
        await WaitUntilOnAsync(client, second.Id, timeout.Token);

        using var response = await client.PostAsync($"{set.Path}/requests", null, timeout.Token);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
        var receipt = await response.ReadAsync<SwitchRequestsReceiptBody>();
        await Assert.That(receipt.Requests.Select(r => (r.SwitchId, r.Input))).IsEquivalentTo([(first.Id, 2), (second.Id, 3)]);
        foreach (var request in receipt.Requests)
        {
            await Assert.That(await WaitUntilFinishedAsync(client, request.RequestId, timeout.Token)).IsEqualTo("done");
        }
    }

    private static async Task WaitUntilOnAsync(HttpClient client, Guid switchId, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var got = await client.GetAsync($"/api/switches/{switchId}", cancellationToken);
            if ((await got.ReadAsync<SwitchBody>()).State == "on")
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    private static async Task<string> WaitUntilFinishedAsync(HttpClient client, Guid requestId, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var got = await client.GetAsync($"/api/switch-requests/{requestId}", cancellationToken);
            var status = (await got.ReadAsync<SwitchRequestBody>()).Status;
            if (status is not ("pending" or "pressing"))
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }
}
