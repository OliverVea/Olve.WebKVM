using System.Net.WebSockets;
using Olve.Utilities.Stores;
using Olve.WebKVM.DeviceLink;

namespace Olve.WebKVM.Devices;

/// <summary>
/// <c>/device/link</c>: the WebSocket a device opens to the service (<c>docs/design/device-link.md</c>). Mapped by hand,
/// a written exception to "every endpoint is a contract operation" (<c>docs/STANDARDS.md</c>): TypeSpec's HTTP library
/// can't express an upgrade, and a device has no user, so it is anonymous at the JWT layer and checks its own scheme
/// (<see cref="DeviceLinkAccess"/>) before the upgrade. Its messages are the device contract
/// (<c>src/spec/device/</c>).
/// </summary>
public static class DeviceLinkEndpoint
{
    public const string Path = "/device/link";

    /// <summary>How long a device has for its <c>hello</c> once the socket is open.</summary>
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(10);

    public static void MapDeviceLink(this WebApplication app) =>
        app.Map(Path, (RequestDelegate)HandleAsync).AllowAnonymous();

    private static async Task HandleAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Olve.WebKVM.Devices.DeviceLink");
        var caller = services.GetRequiredService<DeviceLinkAccess>().Authenticate(context.Request.Headers.Authorization.ToString());
        if (caller is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var time = services.GetRequiredService<TimeProvider>();
        if (!context.WebSockets.WebSocketRequestedProtocols.Contains(DeviceSession.SubProtocol, StringComparer.Ordinal))
        {
            using var unsupported = await context.WebSockets.AcceptWebSocketAsync();
            logger.LogWarning("A device opened the link without the {SubProtocol} subprotocol; closed with 4002.", DeviceSession.SubProtocol);
            await new DeviceSession(unsupported, time, logger).CloseAsync((WebSocketCloseStatus)(int)CloseCode.ProtocolUnsupported, "subprotocol unsupported");
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            SubProtocol = DeviceSession.SubProtocol,
            KeepAliveInterval = KeepAliveInterval,
            KeepAliveTimeout = KeepAliveTimeout,
        });
        var session = new DeviceSession(socket, time, logger);
        var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var hello = await session.ReceiveHelloAsync(HelloTimeout, context.RequestAborted);
        if (hello is null)
        {
            return;
        }

        if (hello.Protocol != DeviceSession.Protocol)
        {
            logger.LogWarning("A device speaks protocol {Protocol}, this service {Supported}; closed with 4002.", hello.Protocol, DeviceSession.Protocol);
            await session.CloseAsync((WebSocketCloseStatus)(int)CloseCode.ProtocolUnsupported, "protocol unsupported");
            await session.RunAsync(context.RequestAborted);
            return;
        }

        using var stop = stopping.Register(() => _ = session.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "service stopping"));
        switch (caller)
        {
            case DeviceCaller { Device: var device }:
                var devices = services.GetRequiredService<EntityStore<Device>>();
                var current = devices.TryGet(device.Id, out var stored) && stored is not null ? stored : device;
                await services.GetRequiredService<DeviceHub>().AttachAsync(current, session, context.RequestAborted);
                break;
            case SetupCaller { SetupId: var setupId }:
                await services.GetRequiredService<DeviceSetups>().AttachAsync(setupId, session, context.RequestAborted);
                break;
        }

        await session.RunAsync(context.RequestAborted);
    }
}
