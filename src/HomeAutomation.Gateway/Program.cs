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
    return new JsonAutomationStore(Path.Combine(o.DataPath, "automations.json"), sp.GetRequiredService<ILogger<JsonAutomationStore>>());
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
    return new HomeConfigStore(Path.Combine(o.DataPath, "home.json"), sp.GetRequiredService<IEventBus>(), sp.GetRequiredService<ILogger<HomeConfigStore>>());
});
builder.Services.AddHttpClient<AnalyticsClient>((sp, http) =>
{
    var url = sp.GetRequiredService<IOptions<GatewayOptions>>().Value.AnalyticsUrl;
    if (!string.IsNullOrWhiteSpace(url)) http.BaseAddress = new Uri(url.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddHostedService<EngineHostedService>();
builder.Services.AddHostedService<NatsBridge>();
// The UI is served by the gateway itself, so browsers only need same-origin access. Cross-origin access (e.g. a UI
// hosted elsewhere) must be opted into with Gateway:AllowedOrigins; there is no wildcard.
var allowedOrigins = builder.Configuration.GetSection("Gateway:AllowedOrigins").Get<string[]>() ?? [];
if (allowedOrigins.Length > 0)
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
var started = Stopwatch.StartNew();

if (allowedOrigins.Length > 0) app.UseCors();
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

api.MapPut("/automations/{id}", async (string id, AutomationRule rule, AutomationEngine automations, DeviceRegistry registry, JsonAutomationStore store, CancellationToken ct) =>
{
    if (rule.Id != id) return Results.BadRequest(new { error = "id in path and body differ" });
    if (AutomationValidation.Validate(rule, registry) is { } error) return Results.BadRequest(new { error });
    automations.Upsert(rule);
    // The snapshot is taken inside the store's lock, so concurrent saves always end with the newest rule set on disk.
    await store.SaveAsync(() => automations.Rules, ct);
    return Results.Ok(rule);
});

api.MapDelete("/automations/{id}", async (string id, AutomationEngine automations, JsonAutomationStore store, CancellationToken ct) =>
{
    if (!automations.Remove(id)) return Results.NotFound();
    await store.SaveAsync(() => automations.Rules, ct);
    return Results.NoContent();
});

// ---- Home configuration: rooms, device names/placement, settings ----

api.MapGet("/home", (HomeConfigStore home) => home.Current);

api.MapPut("/home/settings", async (HomeSettingsPatch patch, HomeConfigStore home, CancellationToken ct) =>
{
    // Missing fields keep their current value.
    if (patch.TariffPerKwh is < 0 or > 1000 || patch.TariffPerKwh is double.NaN) return Results.BadRequest(new { error = "tariff out of range" });
    if (patch.HomeName is not null && string.IsNullOrWhiteSpace(patch.HomeName)) return Results.BadRequest(new { error = "the home needs a name" });
    if (patch.Currency is not null && string.IsNullOrWhiteSpace(patch.Currency)) return Results.BadRequest(new { error = "currency must not be empty" });
    if (patch.TimeZone is not null && !TimeZoneInfo.TryFindSystemTimeZoneById(patch.TimeZone, out _))
        return Results.BadRequest(new { error = $"unknown time zone '{patch.TimeZone}'" });
    var cfg = await home.UpdateAsync(c => c with
    {
        Settings = c.Settings with
        {
            HomeName = patch.HomeName?.Trim() ?? c.Settings.HomeName,
            TariffPerKwh = patch.TariffPerKwh ?? c.Settings.TariffPerKwh,
            Currency = patch.Currency?.Trim() ?? c.Settings.Currency,
            TimeZone = patch.TimeZone ?? c.Settings.TimeZone,
        },
    }, ct);
    return Results.Ok(cfg.Settings);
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

// Forget a device: drop it from the registry and from the home config (name, room). Clients get device_removed.
// If the device is still online and announces itself again it comes back as a new, unadopted device.
api.MapDelete("/devices/{id}", async (string id, DeviceRegistry registry, HomeConfigStore home, CancellationToken ct) =>
{
    var inConfig = home.Current.Devices.ContainsKey(id);
    var removed = registry.Remove(id);
    if (!removed && !inConfig) return Results.NotFound();
    if (inConfig)
        await home.UpdateAsync(c => c with { Devices = c.Devices.Where(kv => kv.Key != id).ToDictionary() }, ct);
    return Results.NoContent();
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
        var daily = ParseDays(body);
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

// Tolerates an unexpected analytics response (missing or malformed "days") instead of failing the whole summary.
static List<EnergyDay> ParseDays(JsonElement? body)
{
    if (body is not { ValueKind: JsonValueKind.Object } b || !b.TryGetProperty("days", out var days) || days.ValueKind != JsonValueKind.Array)
        return [];
    var result = new List<EnergyDay>();
    foreach (var e in days.EnumerateArray())
    {
        if (e.ValueKind == JsonValueKind.Object
            && e.TryGetProperty("date", out var date) && date.ValueKind == JsonValueKind.String
            && e.TryGetProperty("kwh", out var kwh) && kwh.TryGetDouble(out var k))
            result.Add(new EnergyDay(date.GetString()!, k));
    }
    return result;
}

static TimeZoneInfo FindZone(string id)
{
    try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
    catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
}

app.Map("/ws", (HttpContext http, DeviceRegistry registry, IEventBus bus) => WebSocketHandler.HandleAsync(http, registry, bus, allowedOrigins));

// Single-page UI fallback when the UI is bundled into wwwroot.
if (Directory.Exists(Path.Combine(app.Environment.ContentRootPath, "wwwroot")))
    app.MapFallbackToFile("index.html", staticFiles);

// Make sure the automation engine subscribes at startup.
app.Services.GetRequiredService<AutomationEngine>();

await app.RunAsync();
return 0;

public sealed record CommandRequest(string Capability, JsonElement Value);
public sealed record HomeSettingsPatch(string? HomeName, double? TariffPerKwh, string? Currency, string? TimeZone);
public sealed record RoomRequest(string Name, string? Icon, int? Order);
public sealed record DeviceMetaPatch(string? Name, string? RoomId, string? Icon, bool? Adopted, bool? Favourite, Dictionary<string, string>? ComponentNames);
public sealed record EnergyDay(string Date, double Kwh);
public sealed record EnergyMeter(string DeviceId, string Name, double? PowerW, IReadOnlyList<EnergyDay> Days);

public partial class Program;
