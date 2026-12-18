using System.Diagnostics;
using System.Text.Json;
using HomeAutomation.Adapters.Mqtt;
using HomeAutomation.Core.Automation;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;
using HomeAutomation.Core.Model;
using HomeAutomation.Gateway.Services;
using Microsoft.Extensions.Options;

// Container liveness probe (the runtime image has no curl): `dotnet HomeAutomation.Gateway.dll --healthcheck`.
if (args is ["--healthcheck"])
{
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    try { return (await probe.GetAsync("http://127.0.0.1:8080/api/live")).IsSuccessStatusCode ? 0 : 1; }
    catch { return 1; }
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection("Gateway"));
builder.Services.ConfigureHttpJsonOptions(o => Json.Configure(o.SerializerOptions));

builder.Services.AddSingleton<InMemoryEventBus>();
builder.Services.AddSingleton<IEventBus>(sp => sp.GetRequiredService<InMemoryEventBus>());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DeviceRegistry>();
builder.Services.AddSingleton<HomeEngine>();
builder.Services.AddSingleton<AutomationEngine>();
builder.Services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
    return new JsonAutomationStore(Path.Combine(o.DataPath, "automations.json"));
});
builder.Services.AddSingleton(sp =>
{
    var m = sp.GetRequiredService<IOptions<GatewayOptions>>().Value.Mqtt;
    return new MqttConnection(new MqttConnectionOptions
    {
        Host = m.Host, Port = m.Port, Username = m.Username, Password = m.Password,
        ClientId = "has-core-" + Guid.NewGuid().ToString("N")[..8],
    }, sp.GetRequiredService<ILogger<MqttConnection>>());
});
builder.Services.AddHostedService<EngineHostedService>();
builder.Services.AddHostedService<NatsBridge>();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
var started = Stopwatch.StartNew();

app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseDefaultFiles();
app.UseStaticFiles();

var api = app.MapGroup("/api");

api.MapGet("/live", () => Results.Ok(new { status = "alive" }));

api.MapGet("/health", (HomeEngine engine, MqttConnection mqtt, InMemoryEventBus bus) =>
{
    var adapters = engine.Health();
    var healthy = mqtt.IsConnected && adapters.Values.All(a => a.Status == HomeAutomation.Core.Adapters.HealthStatus.Healthy);
    return Results.Json(new
    {
        status = healthy ? "healthy" : "degraded",
        uptimeSeconds = (long)started.Elapsed.TotalSeconds,
        mqttConnected = mqtt.IsConnected,
        mqttReconnects = mqtt.ReconnectCount,
        devices = engine.Registry.Count,
        eventsPublished = bus.PublishedCount,
        droppedEvents = bus.DroppedPerSubscriber().Where(kv => kv.Value > 0).ToDictionary(),
        adapters,
    }, Json.Options, statusCode: healthy ? 200 : 503);
});

api.MapGet("/devices", (DeviceRegistry registry) => registry.All().OrderBy(d => d.Descriptor.Name));

api.MapGet("/devices/{id}", (string id, DeviceRegistry registry)
    => registry.Get(id) is { } d ? Results.Ok(d) : Results.NotFound());

api.MapPost("/devices/{id}/commands", async (string id, CommandRequest req, HomeEngine engine, CancellationToken ct) =>
{
    if (engine.Registry.Get(id) is null) return Results.NotFound(new { error = $"unknown device '{id}'" });
    var result = await engine.ExecuteAsync(new DeviceCommand(id, req.Capability, req.Value), "api", ct);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

api.MapGet("/automations", (AutomationEngine automations) => automations.Rules);

api.MapPut("/automations/{id}", async (string id, AutomationRule rule, AutomationEngine automations, JsonAutomationStore store, CancellationToken ct) =>
{
    if (rule.Id != id) return Results.BadRequest(new { error = "id in path and body differ" });
    if (rule.Actions.Count == 0) return Results.BadRequest(new { error = "an automation needs at least one action" });
    automations.Upsert(rule);
    await store.SaveAsync(automations.Rules, ct);
    return Results.Ok(rule);
});

api.MapDelete("/automations/{id}", async (string id, AutomationEngine automations, JsonAutomationStore store, CancellationToken ct) =>
{
    if (!automations.Remove(id)) return Results.NotFound();
    await store.SaveAsync(automations.Rules, ct);
    return Results.NoContent();
});

app.Map("/ws", (HttpContext http, DeviceRegistry registry, IEventBus bus) => WebSocketHandler.HandleAsync(http, registry, bus));

// Single-page UI fallback when the UI is bundled into wwwroot.
if (Directory.Exists(Path.Combine(app.Environment.ContentRootPath, "wwwroot")))
    app.MapFallbackToFile("index.html");

// Make sure the automation engine subscribes at startup.
app.Services.GetRequiredService<AutomationEngine>();

await app.RunAsync();
return 0;

public sealed record CommandRequest(string Capability, JsonElement Value);

public partial class Program;
