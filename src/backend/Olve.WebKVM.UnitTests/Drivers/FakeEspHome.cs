using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Olve.WebKVM.UnitTests.Drivers;

/// <summary>
/// One XIAO's ESPHome web server as the driver sees it over HTTP. <c>GET /events</c> answers an event stream that
/// the test writes (<see cref="SendAsync(string)"/>, in the firmware's framing: <see cref="EspHomeWire"/>);
/// <c>POST /button/Input%20N/press</c> answers <see cref="PressStatus"/> and sends what <see cref="OnPress"/> returns
/// down the stream, as the XIAO reports a press. A request without the test credentials answers 401; every request
/// is recorded.
/// </summary>
internal sealed class FakeEspHome : HttpMessageHandler
{
    // Test values only.
    public const string Username = "webkvm";
    public const string Password = "test-password";

    private readonly Pipe _stream = new();
    private readonly Lock _lock = new();
    private readonly List<Recorded> _requests = [];

    /// <summary>The answer to a press.</summary>
    public HttpStatusCode PressStatus { get; set; } = HttpStatusCode.OK;

    /// <summary>When set, the XIAO is off the network: every request fails to connect.</summary>
    public bool Down { get; set; }

    /// <summary>The events the XIAO sends after a press of the given input.</summary>
    public Func<int, string>? OnPress { get; set; }

    public IReadOnlyList<Recorded> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    public static AuthenticationHeaderValue Authorization(string username = Username, string password = Password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

    /// <summary>Sends raw event-stream text down the open <c>GET /events</c>.</summary>
    public async Task SendAsync(string events) => await _stream.Writer.WriteAsync(Encoding.UTF8.GetBytes(events));

    /// <summary>Closes the event stream, as a XIAO that restarts.</summary>
    public Task EndAsync() => _stream.Writer.CompleteAsync().AsTask();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        lock (_lock)
        {
            _requests.Add(new Recorded(
                request.Method,
                request.RequestUri!.AbsolutePath,
                request.Headers.Authorization?.ToString(),
                string.Join(",", request.Headers.Accept),
                body?.Length));
        }

        if (Down)
        {
            throw new HttpRequestException("Connection refused (kvm-poc.local:80)");
        }

        if (request.Headers.Authorization?.ToString() != Authorization().ToString())
        {
            var refused = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            refused.Headers.WwwAuthenticate.ParseAdd("Basic realm=\"Login Required\"");
            return refused;
        }

        var path = request.RequestUri.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/events")
        {
            var content = new StreamContent(_stream.Reader.AsStream());
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }

        const string press = "/button/Input%20";
        if (request.Method == HttpMethod.Post && path.StartsWith(press, StringComparison.Ordinal) && path.EndsWith("/press", StringComparison.Ordinal)
            && int.TryParse(path[press.Length..^"/press".Length], out var input))
        {
            if (PressStatus == HttpStatusCode.OK && OnPress is { } reported)
            {
                await SendAsync(reported(input));
            }

            return new HttpResponseMessage(PressStatus);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public sealed record Recorded(HttpMethod Method, string Path, string? Authorization, string Accept, int? BodyLength);
}
