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
builder.Services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
    return new HomeConfigStore(Path.Combine(o.DataPath, "home.json"), sp.GetRequiredService<IEventBus>());
});
builder.Services.AddHttpClient<AnalyticsClient>((sp, http) =>
{
    var url = sp.GetRequiredService<IOptions<GatewayOptions>>().Value.AnalyticsUrl;
    if (!string.IsNullOrWhiteSpace(url)) http.BaseAddress = new Uri(url.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddHostedService<EngineHostedService>();
builder.Services.AddHostedService<NatsBridge>();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
var started = Stopwatch.StartNew();

app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseDefaultFiles();
// The page itself must never be cached, or a browser keeps showing the previous UI after an update;
// the hashed /assets files it points to can be cached forever.
var staticFiles = new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var headers = ctx.Context.Response.Headers;
        if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) headers.CacheControl = "no-cache";
        else if (ctx.Context.Request.Path.StartsWithSegments("/assets")) headers.CacheControl = "public, max-age=31536000, immutable";
    },
};
app.UseStaticFiles(staticFiles);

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

api.MapGet("/mqtt/traffic", (long? after, MqttConnection mqtt) => Results.Ok(new { capacity = mqtt.Traffic.Capacity, messages = mqtt.Traffic.Since(after ?? 0) }));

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

// ---- Home configuration: rooms, device names/placement, settings ----

api.MapGet("/home", (HomeConfigStore home) => home.Current);

api.MapPut("/home/settings", async (HomeSettings settings, HomeConfigStore home, CancellationToken ct) =>
{
    if (settings.TariffPerKwh < 0 || settings.TariffPerKwh > 1000) return Results.BadRequest(new { error = "tariff out of range" });
    return Results.Ok((await home.UpdateAsync(c => c with { Settings = settings }, ct)).Settings);
});

api.MapPut("/rooms/{id}", async (string id, RoomRequest req, HomeConfigStore home, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Name)) return Results.BadRequest(new { error = "a room needs a name" });
    var cfg = await home.UpdateAsync(c =>
    {
        var rooms = c.Rooms.Where(r => r.Id != id).ToList();
        var existing = c.Rooms.FirstOrDefault(r => r.Id == id);
        rooms.Add(new Room(id, req.Name.Trim(), req.Icon ?? existing?.Icon ?? "home", req.Order ?? existing?.Order ?? c.Rooms.Count));
        return c with { Rooms = rooms.OrderBy(r => r.Order).ToList() };
    }, ct);
    return Results.Ok(cfg.Rooms.First(r => r.Id == id));
});

api.MapDelete("/rooms/{id}", async (string id, HomeConfigStore home, CancellationToken ct) =>
{
    if (home.Current.Rooms.All(r => r.Id != id)) return Results.NotFound();
    await home.UpdateAsync(c => c with
    {
        Rooms = c.Rooms.Where(r => r.Id != id).ToList(),
        Devices = c.Devices.ToDictionary(kv => kv.Key, kv => kv.Value.RoomId == id ? kv.Value with { RoomId = null } : kv.Value),
    }, ct);
    return Results.NoContent();
});

api.MapMethods("/devices/{id}", ["PATCH"], async (string id, DeviceMetaPatch patch, DeviceRegistry registry, HomeConfigStore home, CancellationToken ct) =>
{
    if (registry.Get(id) is null && !home.Current.Devices.ContainsKey(id)) return Results.NotFound();
    if (patch.RoomId is { Length: > 0 } roomId && home.Current.Rooms.All(r => r.Id != roomId))
        return Results.BadRequest(new { error = $"unknown room '{roomId}'" });
    var cfg = await home.UpdateDeviceAsync(id, m => m with
    {
        Name = patch.Name is null ? m.Name : (patch.Name.Trim() is { Length: > 0 } n ? n : null),
        RoomId = patch.RoomId is null ? m.RoomId : (patch.RoomId.Length > 0 ? patch.RoomId : null),
        Icon = patch.Icon ?? m.Icon,
        Adopted = patch.Adopted ?? m.Adopted,
        Favourite = patch.Favourite ?? m.Favourite,
        ComponentNames = patch.ComponentNames ?? m.ComponentNames,
    }, ct);
    return Results.Ok(cfg.Devices[id]);
});

// ---- History and energy (served by the analytics service, proxied so the UI talks to one host) ----

api.MapGet("/history/{deviceId}/{capabilityId}", async (string deviceId, string capabilityId, double? hours, int? bucket, AnalyticsClient analytics, CancellationToken ct) =>
{
    var q = $"history/{Uri.EscapeDataString(deviceId)}/{Uri.EscapeDataString(capabilityId)}?hours={(hours ?? 24).ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    if (bucket is > 0) q += $"&bucket={bucket}";
    var (status, body) = await analytics.GetAsync(q, ct);
    return body is { } b ? Results.Json(b) : Results.StatusCode((int)status);
});

api.MapGet("/energy/summary", async (int? days, DeviceRegistry registry, HomeConfigStore home, AnalyticsClient analytics, CancellationToken ct) =>
{
    var settings = home.Current.Settings;
    var d = Math.Clamp(days ?? 7, 1, 90);
    var meters = registry.All().Where(x => x.Descriptor.FindCapability("energy_total:measurement") is not null).ToList();
    var results = await Task.WhenAll(meters.Select(async m =>
    {
        var (_, body) = await analytics.GetAsync($"energy/{Uri.EscapeDataString(m.Descriptor.Id)}/daily?days={d}&tz={Uri.EscapeDataString(settings.TimeZone)}", ct);
        var daily = body?.GetProperty("days").EnumerateArray()
            .Select(e => new EnergyDay(e.GetProperty("date").GetString()!, e.GetProperty("kwh").GetDouble())).ToList() ?? [];
        var power = m.State.GetValueOrDefault("energy_power:measurement") as double?;
        return new EnergyMeter(m.Descriptor.Id, home.Current.Devices.GetValueOrDefault(m.Descriptor.Id)?.Name ?? m.Descriptor.Name, power, daily);
    }));
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, FindZone(settings.TimeZone)).DateTime).ToString("yyyy-MM-dd");
    var todayKwh = results.Sum(r => r.Days.FirstOrDefault(x => x.Date == today)?.Kwh ?? 0);
    return Results.Ok(new
    {
        historyAvailable = analytics.Configured,
        today,
        powerNowW = results.Sum(r => r.PowerW ?? 0),
        todayKwh = Math.Round(todayKwh, 3),
        todayCost = Math.Round(todayKwh * settings.TariffPerKwh, 2),
        tariffPerKwh = settings.TariffPerKwh,
        currency = settings.Currency,
        meters = results,
    });
});

static TimeZoneInfo FindZone(string id)
{
    try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
    catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
}

app.Map("/ws", (HttpContext http, DeviceRegistry registry, IEventBus bus) => WebSocketHandler.HandleAsync(http, registry, bus));

// Single-page UI fallback when the UI is bundled into wwwroot.
if (Directory.Exists(Path.Combine(app.Environment.ContentRootPath, "wwwroot")))
    app.MapFallbackToFile("index.html", staticFiles);

// Make sure the automation engine subscribes at startup.
app.Services.GetRequiredService<AutomationEngine>();

await app.RunAsync();
return 0;

public sealed record CommandRequest(string Capability, JsonElement Value);
public sealed record RoomRequest(string Name, string? Icon, int? Order);
public sealed record DeviceMetaPatch(string? Name, string? RoomId, string? Icon, bool? Adopted, bool? Favourite, Dictionary<string, string>? ComponentNames);
public sealed record EnergyDay(string Date, double Kwh);
public sealed record EnergyMeter(string DeviceId, string Name, double? PowerW, IReadOnlyList<EnergyDay> Days);

public partial class Program;
