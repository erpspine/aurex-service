using Aurex.SyncAgent;
using Aurex.SyncAgent.Configuration;
using Aurex.SyncAgent.Services;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using System.Text.Json;

var controllerCallbackJsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = null,
    DictionaryKeyPolicy = null
};

using var instanceMutex = new Mutex(
    initiallyOwned: true,
    name: OperatingSystem.IsWindows() ? @"Global\Aurex.SyncAgent" : "Aurex.SyncAgent",
    createdNew: out var ownsInstance);
if (!ownsInstance)
{
    Console.Error.WriteLine("Aurex Sync Agent is already running. Open http://127.0.0.1:5077/");
    return;
}

var builder = WebApplication.CreateBuilder(args);

if (OperatingSystem.IsWindows())
{
    builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(
        null,
        LogLevel.None);
}

if (WindowsServiceHelpers.IsWindowsService() && !Environment.UserInteractive)
{
    builder.Host.UseWindowsService(options => options.ServiceName = "Aurex Sync Agent");
}
builder.Services
    .AddOptions<AgentOptions>()
    .Bind(builder.Configuration.GetSection(AgentOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddHttpClient();
builder.Services.AddSingleton<LocalStore>();
builder.Services.AddSingleton<CloudClient>();
builder.Services.AddSingleton<AccessControllerClient>();
builder.Services.AddSingleton<AccessCoordinator>();
builder.Services.AddSingleton<ZojeCallbackHandler>();
builder.Services.AddSingleton<AgentStatus>();
builder.Services.AddHostedService<SyncWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<LocalStore>().InitializeAsync();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", (AgentStatus status) => Results.Ok(status.Snapshot()));
app.MapGet("/api/status", async (
    LocalStore store,
    CancellationToken cancellationToken) =>
    Results.Ok(await store.GetDiagnosticsAsync(cancellationToken)));
app.MapGet("/api/attendance/diagnostics", async (
    LocalStore store,
    CancellationToken cancellationToken) =>
    Results.Ok(await store.GetAttendanceDiagnosticsAsync(cancellationToken)));
app.MapPost("/api/access/scan", async (
    ScanRequest request,
    AccessCoordinator coordinator,
    CancellationToken cancellationToken) =>
{
    var result = await coordinator.ProcessAsync(request, cancellationToken);
    return result.Allowed ? Results.Ok(result) : Results.Json(result, statusCode: 403);
});
app.MapPost("/api/controller/callback", async (
    ZojeRequest request,
    ZojeCallbackHandler handler,
    CancellationToken cancellationToken) =>
{
    var response = await handler.HandleAsync(request, cancellationToken);
    return Results.Json(response, controllerCallbackJsonOptions);
});
app.MapPost("/api/AcsEvent", async (
    ZojeRequest request,
    ZojeCallbackHandler handler,
    CancellationToken cancellationToken) =>
{
    var response = await handler.HandleAsync(request, cancellationToken);
    return Results.Json(response, controllerCallbackJsonOptions);
});
app.MapPost("/api/AcsStatus", async (
    ZojeRequest request,
    ZojeCallbackHandler handler,
    CancellationToken cancellationToken) =>
{
    var response = await handler.HandleAsync(request, cancellationToken);
    return Results.Json(response, controllerCallbackJsonOptions);
});
app.MapPost("/api/CardEvent", async (
    ZojeRequest request,
    ZojeCallbackHandler handler,
    CancellationToken cancellationToken) =>
{
    var response = await handler.HandleAsync(request, cancellationToken);
    return Results.Json(response, controllerCallbackJsonOptions);
});
app.MapPost("/api/Status", async (
    ZojeRequest request,
    ZojeCallbackHandler handler,
    CancellationToken cancellationToken) =>
{
    var response = await handler.HandleAsync(request, cancellationToken);
    return Results.Json(response, controllerCallbackJsonOptions);
});

await app.StartAsync();

var agentOptions = app.Services.GetRequiredService<IOptions<AgentOptions>>().Value;
if (Environment.UserInteractive && agentOptions.OpenDashboardOnStart)
{
    try
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "http://127.0.0.1:5077/",
            UseShellExecute = true
        });
    }
    catch
    {
        Console.WriteLine("Open http://127.0.0.1:5077/ in your browser.");
    }
}

await app.WaitForShutdownAsync();
