using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Olve.WebKVM.ApiTests;

/// <summary>
/// One XIAO's ESPHome web server on a real socket (127.0.0.1, a free port), for the ESPHome driver end to end. Every
/// request needs Basic auth with <see cref="Username"/> and the password it was started with, else it answers 401 with
/// a challenge. <c>GET /events</c> streams as ESPHome's <c>web_server</c> version 3 does: the config ping and each
/// entity's state on connect, then each change, and a ping every 10 s. <c>POST /button/Input%20N/press</c> answers 200,
/// then reports the switch moving to input N as the firmware does. Its framing is written by hand from the switches'
/// event streams, not shared with the service. Every request is recorded.
/// </summary>
public sealed class FakeXiao : IAsyncDisposable
{
    // Test values only: the ESPHome target runs with them (ApiFactory, tools/api-image.sh).
    public const string Username = "apitest";
    public const string Password = "apitest-xiao-password";

    private const string PressPrefix = "/button/Input%20";
    private const string PressSuffix = "/press";
    private static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(10);

    private readonly HttpListener _listener;
    private readonly string _authorization;
    private readonly ConcurrentDictionary<Guid, Channel<string>> _streams = new();
    private readonly ConcurrentQueue<Recorded> _requests = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private string _activeInput;

    private FakeXiao(HttpListener listener, Uri url, string password, string activeInput)
    {
        _listener = listener;
        _authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{password}"));
        _activeInput = activeInput;
        Url = url;
        _accepting = Task.Run(AcceptAsync);
    }

    /// <summary>Where the service reaches it: a switch's <c>address</c>.</summary>
    public Uri Url { get; }

    /// <summary>Completes with the first request it got.</summary>
    public TaskCompletionSource<Recorded> FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<Recorded> Requests => [.. _requests];

    /// <summary>Starts one whose switch shows <paramref name="activeInput"/> (<c>1</c> to <c>4</c>, <c>off</c> or <c>starting</c>).</summary>
    public static FakeXiao Start(string activeInput = "4", string password = Password)
    {
        for (var attempt = 1; ; attempt++)
        {
            var url = new Uri($"http://127.0.0.1:{FreePort()}/");
            var listener = new HttpListener();
            listener.Prefixes.Add(url.ToString());
            try
            {
                listener.Start();
                return new FakeXiao(listener, url, password, activeInput);
            }
            catch (HttpListenerException) when (attempt < 3)
            {
                // Another process took the port between probing and listening.
                listener.Close();
            }
        }
    }

    /// <summary>Reports the switch at <paramref name="activeInput"/> down every open event stream.</summary>
    public void Report(string activeInput)
    {
        _activeInput = activeInput;
        Broadcast(ActiveInput(activeInput));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Close();
        await _accepting;
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var (request, response) = (context.Request, context.Response);
        try
        {
            var recorded = new Recorded(
                request.HttpMethod,
                request.RawUrl ?? string.Empty,
                request.Headers["Authorization"] == _authorization,
                Math.Max(request.ContentLength64, 0));
            _requests.Enqueue(recorded);
            FirstRequest.TrySetResult(recorded);

            if (!recorded.Authorized)
            {
                response.StatusCode = (int)HttpStatusCode.Unauthorized;
                response.AddHeader("WWW-Authenticate", "Basic realm=\"Login Required\"");
                response.Close();
            }
            else if (recorded is { Method: "GET", Path: "/events" })
            {
                await StreamAsync(response);
            }
            else if (recorded.Method == "POST" && recorded.Path.StartsWith(PressPrefix, StringComparison.Ordinal)
                && recorded.Path.EndsWith(PressSuffix, StringComparison.Ordinal)
                && int.TryParse(recorded.Path[PressPrefix.Length..^PressSuffix.Length], out var input))
            {
                response.StatusCode = (int)HttpStatusCode.OK;
                response.Close();
                // As the firmware does: the line pulled, JP1's SW strobe, then the new input.
                Broadcast(State("""{"id":"binary_sensor/Switching","value":true,"state":"ON"}"""));
                Broadcast(State("""{"id":"binary_sensor/Switching","value":false,"state":"OFF"}"""));
                Report($"{input}");
            }
            else
            {
                response.StatusCode = (int)HttpStatusCode.NotFound;
                response.Close();
            }
        }
        catch (Exception exception) when (exception is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The service hung up, or the test is over.
        }
    }

    private async Task StreamAsync(HttpListenerResponse response)
    {
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = "text/event-stream";
        response.SendChunked = true;
        var id = Guid.NewGuid();
        var events = Channel.CreateUnbounded<string>();
        _streams[id] = events;
        try
        {
            await WriteAsync(response, Connect(_activeInput));
            var uptime = 4213L;
            while (!_stop.IsCancellationRequested)
            {
                using var ping = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                ping.CancelAfter(PingEvery);
                string next;
                try
                {
                    next = await events.Reader.ReadAsync(ping.Token);
                }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
                {
                    uptime += (long)PingEvery.TotalSeconds;
                    next = Uptime(uptime);
                }

                await WriteAsync(response, next);
            }
        }
        catch (OperationCanceledException)
        {
            // The test is over.
        }
        finally
        {
            _streams.TryRemove(id, out _);
            response.Abort();
        }
    }

    private void Broadcast(string events)
    {
        foreach (var stream in _streams.Values)
        {
            stream.Writer.TryWrite(events);
        }
    }

    private static async Task WriteAsync(HttpListenerResponse response, string events)
    {
        await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(events));
        await response.OutputStream.FlushAsync();
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    // The framing of the switches' firmware (ESPHome 2026.11.2, web_server version 3 on ESP-IDF): CRLF line ends; a
    // ping carries retry: and id: (the XIAO's millis), a state event neither.
    private static string Ping(string json, long millis) => $"retry: 30000\r\nid: {millis}\r\nevent: ping\r\ndata: {json}\r\n\r\n";

    private static string Uptime(long seconds) => Ping($$"""{"uptime":{{seconds}}}""", seconds * 1000);

    private static string State(string json) => $"event: state\r\ndata: {json}\r\n\r\n";

    private static string ActiveInput(string state) =>
        State($$"""{"id":"text_sensor/Active input","value":"{{state}}","state":"{{state}}"}""");

    // On connect: the config ping, then every entity's state with its details, one per event (trimmed to a few).
    private static string Connect(string activeInput) =>
        Ping("""{"title":"API test XIAO","comment":"","ota":true,"log":true,"lang":"en","uptime":4213}""", 4213021)
        + State("""{"id":"button/Input 1","domain":"button","name":"Input 1","entity_category":0}""")
        + State("""{"id":"button/Input 2","domain":"button","name":"Input 2","entity_category":0}""")
        + State("""{"id":"binary_sensor/Switching","domain":"binary_sensor","name":"Switching","entity_category":0,"value":false,"state":"OFF"}""")
        + State($$"""{"id":"text_sensor/Active input","domain":"text_sensor","name":"Active input","icon":"mdi:video-input-hdmi","entity_category":0,"value":"{{activeInput}}","state":"{{activeInput}}"}""")
        + State("""{"id":"sensor/WiFi signal","domain":"sensor","name":"WiFi signal","entity_category":0,"value":-61,"state":"-61 dBm","uom":"dBm"}""");

    /// <summary>A request as it arrived: its raw path, and whether it carried the credentials.</summary>
    public sealed record Recorded(string Method, string Path, bool Authorized, long BodyLength);
}
