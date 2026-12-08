using System.Net;
using System.Text;
using System.Text.Json;

namespace Olve.WebKVM.ApiTests;

// Connecting is safe against any target. Only the two request tests use a switch, and only the reserved
// ApiTarget.TestSwitchKey switch, one at a time: they run in process (InMemory driver) or where the target
// opts in with API_MAY_PRESS=1 (tools/api-image.sh), and skip everywhere else.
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
    [NotInParallel(ApiTarget.TestSwitchKey)]
    public async Task RequestInput_StreamsPendingPressing_ThenTheNewInput_ThenDone()
    {
        Skip.Unless(target.MayPress,
            $"Presses the '{ApiTarget.TestSwitchKey}' switch: runs in process, or with {ApiTarget.MayPressVariable}=1.");
        using var client = target.CreateAuthenticatedClient();
        using var timeout = new CancellationTokenSource(Deadline);
        using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var events = new SseReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await Assert.That((await events.NextAsync(timeout.Token)).Type).IsEqualTo("hello");

        var testSwitch = await WaitUntilOnAsync(client, events, timeout.Token);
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
    [NotInParallel(ApiTarget.TestSwitchKey)]
    public async Task RequestCurrentInput_StreamsPendingThenDone_AndNeverPressing()
    {
        Skip.Unless(target.MayPress,
            $"Requests the '{ApiTarget.TestSwitchKey}' switch: runs in process, or with {ApiTarget.MayPressVariable}=1.");
        using var client = target.CreateAuthenticatedClient();
        using var timeout = new CancellationTokenSource(Deadline);
        using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var events = new SseReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await Assert.That((await events.NextAsync(timeout.Token)).Type).IsEqualTo("hello");

        var testSwitch = await WaitUntilOnAsync(client, events, timeout.Token);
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

    // The test switch as soon as it reads on: GET it, else wait for its switch.state. The stream is open
    // first, so a change between the two still arrives.
    private static async Task<SwitchBody> WaitUntilOnAsync(HttpClient client, SseReader events, CancellationToken cancellationToken)
    {
        using var listed = await client.GetAsync("/api/switches", cancellationToken);
        if ((await listed.ReadAsync<IReadOnlyList<SwitchBody>>()).FirstOrDefault(IsTestSwitchOn) is { } on)
        {
            return on;
        }

        try
        {
            while (true)
            {
                var next = await events.NextAsync(cancellationToken);
                if (next.Type == "switch.state" && next.Read<SwitchBody>() is { } state && IsTestSwitchOn(state))
                {
                    return state;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Switch '{ApiTarget.TestSwitchKey}' never read on: is it configured on the target?");
        }
    }

    private static bool IsTestSwitchOn(SwitchBody kvmSwitch) => kvmSwitch.Key == ApiTarget.TestSwitchKey && kvmSwitch.State == "on";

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
