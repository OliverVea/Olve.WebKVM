using System.Net;
using System.Text;
using System.Text.Json;

namespace Olve.WebKVM.ApiTests;

// Connecting is safe against any target, and so is removing a switch the test created. The request tests press
// only a switch they created (TestSwitch): they run in process (InMemory driver) or where the target opts in with
// API_MAY_PRESS=1 because it drives no hardware (tools/api-image.sh), and skip everywhere else.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class EventStreamTests(ApiTarget target)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Test]
    public async Task Events_Connect_StartsWithHelloCarryingTheEpoch()
    {
        using var client = target.CreateAuthenticatedClient();
        using var timeout = new CancellationTokenSource(Deadline);

        using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("text/event-stream");
        using var events = new SseReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var hello = await events.NextAsync(timeout.Token);
        await Assert.That(hello.Type).IsEqualTo("hello");
        var epoch = hello.Data.GetProperty("epoch").GetString();
        await Assert.That(string.IsNullOrEmpty(epoch)).IsFalse();
        await Assert.That(hello.Id).StartsWith($"{epoch}-");
    }

    [Test]
    public async Task Events_LastEventIdFromAnotherEpoch_GetsResyncAfterHello()
    {
        using var client = target.CreateAuthenticatedClient();
        using var timeout = new CancellationTokenSource(Deadline);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        request.Headers.Add("Last-Event-ID", "1-1");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        using var events = new SseReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await Assert.That((await events.NextAsync(timeout.Token)).Type).IsEqualTo("hello");
        await Assert.That((await events.NextAsync(timeout.Token)).Type).IsEqualTo("resync");
    }

    [Test]
    public async Task Events_Unauthenticated_Returns401()
    {
        using var client = target.CreateClient();

        using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task RequestInput_StreamsPendingPressing_ThenTheNewInput_ThenDone()
    {
        Skip.Unless(target.MayPress, $"Presses a switch: runs in process, or with {ApiTarget.MayPressVariable}=1.");
        using var client = target.CreateAuthenticatedClient();
        await using var created = await TestSwitch.CreateAsync(client);
        using var timeout = new CancellationTokenSource(Deadline);
        using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var events = new SseReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await Assert.That((await events.NextAsync(timeout.Token)).Type).IsEqualTo("hello");

        var testSwitch = await WaitUntilAsync(client, events, created.Id, "on", timeout.Token);
        var input = testSwitch.ActiveInput == 1 ? 2 : 1;
        using var posted = await client.PostJsonAsync($"/api/switches/{testSwitch.Id}/requests", new { input });
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
        var requestId = (await posted.ReadAsync<SwitchRequestReceiptBody>()).RequestId;
        await Assert.That(posted.Headers.Location?.OriginalString).IsEqualTo($"/api/switch-requests/{requestId}");

        // The request's statuses, and "switch.state" where the switch first reads the new input, as they arrive.
        var seen = new List<string>();
        while (seen.LastOrDefault() is not ("done" or "failed" or "superseded"))
        {
            var next = await events.NextAsync(timeout.Token);
            if (next.Type == "switch-request" && next.Read<SwitchRequestBody>() is { } changed && changed.RequestId == requestId)
            {
                seen.Add(changed.Status);
            }
            else if (next.Type == "switch.state" && next.Read<SwitchBody>() is { } state && state.Id == testSwitch.Id
                && state.State == "on" && state.ActiveInput == input && !seen.Contains("switch.state"))
            {
                seen.Add("switch.state");
            }
        }

        await Assert.That(seen).IsEquivalentTo(
            ["pending", "pressing", "switch.state", "done"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task RequestCurrentInput_StreamsPendingThenDone_AndNeverPressing()
    {
        Skip.Unless(target.MayPress, $"Requests a switch: runs in process, or with {ApiTarget.MayPressVariable}=1.");
        using var client = target.CreateAuthenticatedClient();
        await using var created = await TestSwitch.CreateAsync(client);
        using var timeout = new CancellationTokenSource(Deadline);
        using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var events = new SseReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await Assert.That((await events.NextAsync(timeout.Token)).Type).IsEqualTo("hello");

        var testSwitch = await WaitUntilAsync(client, events, created.Id, "on", timeout.Token);
        using var posted = await client.PostJsonAsync($"/api/switches/{testSwitch.Id}/requests", new { input = testSwitch.ActiveInput });
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
        var requestId = (await posted.ReadAsync<SwitchRequestReceiptBody>()).RequestId;

        var statuses = new List<string>();
        while (statuses.LastOrDefault() is not ("done" or "failed" or "superseded"))
        {
            var next = await events.NextAsync(timeout.Token);
            if (next.Type == "switch-request" && next.Read<SwitchRequestBody>() is { } changed && changed.RequestId == requestId)
            {
                statuses.Add(changed.Status);
            }
        }

        await Assert.That(statuses).IsEquivalentTo(["pending", "done"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task RequestInput_SwitchThatDoesNotReportItsState_IsDoneOnceItsXiaoTookThePress()
    {
        Skip.Unless(target.MayPress, $"Presses a switch: runs in process, or with {ApiTarget.MayPressVariable}=1.");
        using var client = target.CreateAuthenticatedClient();
        await using var created = await TestSwitch.CreateAsync(client, readsState: false);
        using var timeout = new CancellationTokenSource(Deadline);
        using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var events = new SseReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await Assert.That((await events.NextAsync(timeout.Token)).Type).IsEqualTo("hello");

        var testSwitch = await WaitUntilAsync(client, events, created.Id, "unknown", timeout.Token);
        using var posted = await client.PostJsonAsync($"/api/switches/{testSwitch.Id}/requests", new { input = 2 });
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
        var requestId = (await posted.ReadAsync<SwitchRequestReceiptBody>()).RequestId;

        var statuses = new List<string>();
        while (statuses.LastOrDefault() is not ("done" or "failed" or "superseded"))
        {
            var next = await events.NextAsync(timeout.Token);
            if (next.Type == "switch-request" && next.Read<SwitchRequestBody>() is { } changed && changed.RequestId == requestId)
            {
                statuses.Add(changed.Status);
            }
        }

        await Assert.That(statuses).IsEquivalentTo(["pending", "pressing", "done"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task DeleteSwitch_StreamsSwitchRemoved()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var created = await TestSwitch.CreateAsync(client);
        using var timeout = new CancellationTokenSource(Deadline);
        using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var events = new SseReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await Assert.That((await events.NextAsync(timeout.Token)).Type).IsEqualTo("hello");

        using var deleted = await client.DeleteAsync($"/api/switches/{created.Id}", timeout.Token);
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        while (true)
        {
            var next = await events.NextAsync(timeout.Token);
            if (next.Type == "switch.removed" && next.Read<SwitchRemovedBody>() is { } removed && removed.Id == created.Id)
            {
                await Assert.That(removed.Key).IsEqualTo(created.Key);
                return;
            }
        }
    }

    // The switch as soon as it reads the state: GET it, else wait for its switch.state. The stream is open
    // first, so a change between the two still arrives.
    private static async Task<SwitchBody> WaitUntilAsync(HttpClient client, SseReader events, Guid id, string state, CancellationToken cancellationToken)
    {
        using var got = await client.GetAsync($"/api/switches/{id}", cancellationToken);
        if (await got.ReadAsync<SwitchBody>() is { } current && current.State == state)
        {
            return current;
        }

        try
        {
            while (true)
            {
                var next = await events.NextAsync(cancellationToken);
                if (next.Type == "switch.state" && next.Read<SwitchBody>() is { } changed && changed.Id == id && changed.State == state)
                {
                    return changed;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Switch {id} never read {state}.");
        }
    }

    private sealed record SseEvent(string Type, string? Id, JsonElement Data)
    {
        public T Read<T>() => Data.Deserialize<T>(Wire.Options)!;
    }

    /// <summary>Reads a <c>text/event-stream</c> one event at a time; comment and empty blocks are skipped.</summary>
    private sealed class SseReader(Stream stream) : IDisposable
    {
        private readonly StreamReader _reader = new(stream, Encoding.UTF8);

        public async Task<SseEvent> NextAsync(CancellationToken cancellationToken)
        {
            string? type = null;
            string? id = null;
            var data = new StringBuilder();
            while (true)
            {
                var line = await _reader.ReadLineAsync(cancellationToken) ?? throw new EndOfStreamException("The event stream ended.");
                if (line.Length == 0)
                {
                    if (data.Length > 0)
                    {
                        return new SseEvent(type ?? "message", id, JsonDocument.Parse(data.ToString()).RootElement.Clone());
                    }

                    continue;
                }

                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    type = line["event:".Length..].Trim();
                }
                else if (line.StartsWith("id:", StringComparison.Ordinal))
                {
                    id = line["id:".Length..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    data.Append(line["data:".Length..].TrimStart());
                }
            }
        }

        public void Dispose() => _reader.Dispose();
    }
}
