using System.Text;
using System.Text.Json;

namespace Olve.WebKVM.ApiTests;

/// <summary>One event of <c>/api/events</c>.</summary>
public sealed record SseEvent(string Type, string? Id, JsonElement Data)
{
    public T Read<T>() => Data.Deserialize<T>(Wire.Options)!;
}

/// <summary>Reads a <c>text/event-stream</c> one event at a time; comment and empty blocks are skipped.</summary>
public sealed class SseReader(Stream stream) : IDisposable
{
    private readonly StreamReader _reader = new(stream, Encoding.UTF8);

    /// <summary>Opens <c>/api/events</c> and reads its <c>hello</c>.</summary>
    public static async Task<(HttpResponseMessage Response, SseReader Events)> OpenAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var events = new SseReader(await response.Content.ReadAsStreamAsync(cancellationToken));
        var hello = await events.NextAsync(cancellationToken);
        if (hello.Type != "hello")
        {
            throw new InvalidOperationException($"The event stream started with '{hello.Type}', not 'hello'.");
        }

        return (response, events);
    }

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

    /// <summary>The next event of <paramref name="type"/> that <paramref name="matches"/>; others are skipped.</summary>
    public async Task<T> NextAsync<T>(string type, Func<T, bool> matches, CancellationToken cancellationToken)
    {
        while (true)
        {
            var next = await NextAsync(cancellationToken);
            if (next.Type == type && next.Read<T>() is { } read && matches(read))
            {
                return read;
            }
        }
    }

    public void Dispose() => _reader.Dispose();
}
