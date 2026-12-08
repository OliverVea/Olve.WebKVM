using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Olve.Results;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// The XIAO ESP32C3s running ESPHome inside the switches, through each one's web server (<c>web_server</c> version 3)
/// at <c>Kvm:Switches:&lt;key&gt;:Address</c>, with the Basic auth in <c>Kvm:EspHome</c>. One long-lived
/// <c>GET /events</c> per switch brings its state (the "Active input" sensor) and its log (<see cref="EspHomeEvents"/>);
/// a press is <c>POST /button/Input%20N/press</c>. A stream ends when the XIAO stops answering or sends nothing for
/// <see cref="IdleTimeout"/>; <see cref="SwitchMonitor"/> reconnects.
/// </summary>
public sealed class EspHomeKvmDriver(
    KvmSettings settings,
    HttpMessageHandler handler,
    TimeProvider time,
    ILogger<EspHomeKvmDriver> logger) : IKvmDriver, IDisposable
{
    /// <summary>The web server pings every 10 s, so three missed pings and the XIAO counts as gone.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    // No overall timeout: an event stream stays open for as long as the XIAO answers. A press is bounded by its caller.
    private readonly HttpClient _http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>The handler for the real XIAOs: a short connect timeout, and DNS looked up again now and then (DHCP).</summary>
    public static HttpMessageHandler CreateHandler() =>
        new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

    public async Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken)
    {
        if (AddressOf(kvmSwitch) is not { } address)
        {
            return NoAddress(kvmSwitch);
        }

        // The web server wants a Content-Length on a POST, so an empty body rather than none.
        using var request = Request(HttpMethod.Post, address, $"button/Input%20{input}/press");
        request.Content = new ByteArrayContent([]);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => Result.Success(),
                HttpStatusCode.Unauthorized => new ResultProblem("it refused the credentials (Kvm:EspHome:Username, Kvm:EspHome:Password)."),
                HttpStatusCode.NotFound => new ResultProblem("it has no button 'Input {0}'.", input),
                var status => new ResultProblem("it answered {0} ({1}).", (int)status, status),
            };
        }
        catch (HttpRequestException exception)
        {
            return new ResultProblem(exception, "no answer ({0}).", exception.Message);
        }
    }

    public async IAsyncEnumerable<DriverEvent> StreamEventsAsync(
        KvmSwitch kvmSwitch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var address = AddressOf(kvmSwitch) ?? throw new InvalidOperationException(NoAddress(kvmSwitch).FormattedMessage);

        // Restarted on every event: the stream ends after IdleTimeout without one, pings included.
        using var idle = new CancellationTokenSource(IdleTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle.Token);
        using var response = await ConnectAsync(kvmSwitch, address, linked.Token, cancellationToken);
        await using var body = await response.Content.ReadAsStreamAsync(linked.Token);
        await using var items = SseParser.Create(body).EnumerateAsync(linked.Token).GetAsyncEnumerator(linked.Token);
        var events = new EspHomeEvents(kvmSwitch.Key, logger);
        while (await NextAsync(items, kvmSwitch, cancellationToken) is { } item)
        {
            idle.CancelAfter(IdleTimeout);
            foreach (var driverEvent in events.Read(item.EventType, item.Data))
            {
                yield return driverEvent;
            }
        }
    }

    public void Dispose() => _http.Dispose();

    private async Task<HttpResponseMessage> ConnectAsync(KvmSwitch kvmSwitch, Uri address, CancellationToken token, CancellationToken stopping)
    {
        using var request = Request(HttpMethod.Get, address, "events");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            throw new TimeoutException($"Switch '{kvmSwitch.Key}' at {address} did not answer within {IdleTimeout.TotalSeconds} s.");
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException(
            status == HttpStatusCode.Unauthorized
                ? $"Switch '{kvmSwitch.Key}' at {address} refused the credentials (Kvm:EspHome:Username, Kvm:EspHome:Password)."
                : $"Switch '{kvmSwitch.Key}' at {address} answered {(int)status} ({status}) to GET /events.",
            null,
            status);
    }

    // The next event, or null once the stream ends; silence past IdleTimeout is a timeout, not a cancellation.
    private static async Task<SseItem<string>?> NextAsync(
        IAsyncEnumerator<SseItem<string>> items,
        KvmSwitch kvmSwitch,
        CancellationToken stopping)
    {
        try
        {
            return await items.MoveNextAsync() ? items.Current : null;
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            throw new TimeoutException($"Switch '{kvmSwitch.Key}' sent nothing for {IdleTimeout.TotalSeconds} s, not even a ping.");
        }
    }

    private HttpRequestMessage Request(HttpMethod method, Uri address, string path) =>
        new(method, new Uri(address, path)) { Headers = { Authorization = settings.EspHome?.Header() } };

    // With a trailing slash, so a relative path lands under it.
    private Uri? AddressOf(KvmSwitch kvmSwitch) =>
        settings.Find(kvmSwitch.Key)?.Address is { } address
            ? address.AbsolutePath.EndsWith('/') ? address : new Uri($"{address.AbsoluteUri}/")
            : null;

    private static ResultProblem NoAddress(KvmSwitch kvmSwitch) =>
        new("Switch '{0}' has no address (Kvm:Switches:{0}:Address).", kvmSwitch.Key);
}
