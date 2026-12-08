using Olve.WebKVM.Configuration;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Stores;
using Olve.WebKVM.Streaming;
using Olve.WebKVM.Switches;
using Olve.WebKVM.Targets;
using Olve.Utilities.AsyncOnStartup;
using Olve.Utilities.Stores;

var builder = WebApplication.CreateSlimBuilder(args);

builder.ConfigureHost(args);
builder.ConfigureLogging();
builder.ConfigureAuthentication();
builder.ConfigureTelemetry();
builder.Services.AddApi();
var storage = builder.Services.AddSnapshotStorage(builder.Configuration);
builder.Services.AddDeviceServices(builder.Configuration, storage);
builder.Services.AddKvmServices(builder.Configuration, storage);
builder.Services.AddTargetServices(storage);
builder.Services.AddStreamingServices();

var app = builder.Build();

// Store event handlers are isolated from each other; without this their exceptions are swallowed.
var eventLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Olve.WebKVM.Events");
EventDispatch.OnHandlerException = ex => eventLogger.LogError(ex, "A store event handler threw.");

// Serve the SPA (src/frontend/dist, copied into wwwroot by the Dockerfile) at the site root.
// Static assets and the index fallback are anonymous — the RequireAuthenticatedUser fallback
// policy would otherwise 401 them. In local dev the SPA is served by Vite (`bun run dev`),
// so wwwroot is only populated in the container and this no-ops when running `dotnet run`.
// StaticCaching sets each file's Cache-Control.
app.UseStaticCaching();
app.UseDefaultFiles();
app.UseStaticFiles(StaticCaching.Options());

// The device link (/device/link) is a WebSocket; its pings come from its accept context.
app.UseWebSockets();

// Before authentication: an unmatched /api path answers 404 with a Problem[] to anyone, where the
// fallback policy would answer 401. Any other unmatched path gets the SPA.
app.UseSpa();

app.MapAuthentication();
app.MapApi();
app.MapDeviceLink();

// Start the host (the persister loads its snapshot here), then run one-shot startup tasks
// against the populated stores, then block until shutdown.
await app.StartAsync();
app.Logger.LogInformation("Olve.WebKVM {Version} started", AppVersion.Current);
await app.Services.RunAsyncOnStartup();
await app.WaitForShutdownAsync();

public partial class Program;
