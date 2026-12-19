using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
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
// Malformed JSON / missing body throws instead of a silent empty 400, so the handler below can say what was wrong.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

builder.Services.AddSingleton<InMemoryEventBus>();
builder.Services.AddSingleton<IEventBus>(sp => sp.GetRequiredService<InMemoryEventBus>());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DeviceRegistry>();
builder.Services.AddSingleton<HomeEngine>();
builder.Services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
    return new PendingActionStore(Path.Combine(o.DataPath, "pending.json"), sp.GetRequiredService<ILogger<PendingActionStore>>());
});
builder.Services.AddSingleton(sp => new AutomationEngine(sp.GetRequiredService<HomeEngine>(), sp.GetRequiredService<ILogger<AutomationEngine>>(),
    sp.GetRequiredService<TimeProvider>(), pendingStore: sp.GetRequiredService<PendingActionStore>()));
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
builder.Services.AddHostedService<AutomationScheduler>();
// The UI is served by the gateway itself, so browsers only need same-origin access. Cross-origin access (e.g. a UI
// hosted elsewhere) must be opted into with Gateway:AllowedOrigins; there is no wildcard.
var allowedOrigins = builder.Configuration.GetSection("Gateway:AllowedOrigins").Get<string[]>() ?? [];
if (allowedOrigins.Length > 0)
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
var started = Stopwatch.StartNew();

// Request bodies that can't be read (bad JSON, wrong types, missing required fields) get a readable ProblemDetails.
app.Use(async (ctx, next) =>
{
    try { await next(ctx); }
    catch (BadHttpRequestException ex) when (!ctx.Response.HasStarted)
    {
        var detail = ex.InnerException is JsonException je ? $"{ex.Message} {je.Message}" : ex.Message;
        ctx.Response.Clear();
        await Problem(detail, ex.StatusCode).ExecuteAsync(ctx);
    }
});

if (allowedOrigins.Length > 0) app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseDefaultFiles();
// Hashed /assets/* are long-cached and immutable; index.html (also served by the SPA fallback below) is no-cache.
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

api.MapGet("/health", (HomeEngine engine, MqttConnection mqtt, InMemoryEventBus bus, HomeConfigStore home) =>
{
    var zoneId = home.Current.Settings.TimeZone;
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
        // An unknown zone makes schedules run in UTC.
        timeZone = new { id = zoneId, valid = AutomationScheduler.IsKnownZone(zoneId, out _) },
    }, Json.Options, statusCode: healthy ? 200 : 503);
});

api.MapGet("/mqtt/traffic", (long? after, MqttConnection mqtt) => Results.Ok(new { capacity = mqtt.Traffic.Capacity, messages = mqtt.Traffic.Since(after ?? 0) }));

api.MapGet("/devices", (DeviceRegistry registry) => registry.All().OrderBy(d => d.Descriptor.Name));

api.MapGet("/devices/{id}", (string id, DeviceRegistry registry)
    => registry.Get(id) is { } d ? Results.Ok(d) : Results.NotFound());

api.MapPost("/devices/{id}/commands", async (string id, CommandRequest req, HomeEngine engine, CancellationToken ct) =>
{
    if (engine.Registry.Get(id) is null) return Results.NotFound(new { error = $"unknown device '{id}'" });
    if (req is null || string.IsNullOrWhiteSpace(req.Capability)) return Bad("a command needs a capability");
    var result = await engine.ExecuteAsync(new DeviceCommand(id, req.Capability, req.Value), "api", ct);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

// Each rule plus what the hub knows about it: lastRunAt (since the hub started) and the referenced devices it can't find.
api.MapGet("/automations", (AutomationEngine automations, DeviceRegistry registry, HomeConfigStore home)
    => automations.Rules.Select(r => RuleView(r, automations, registry, home.Current.Settings)).ToList());

api.MapPut("/automations/{id}", async (string id, AutomationRule rule, AutomationEngine automations, DeviceRegistry registry,
    JsonAutomationStore store, HomeConfigStore home, IEventBus bus, ILogger<Program> log) =>
{
    if (rule is null) return Bad("the request needs an automation in its body");
    if (rule.Id != id) return Bad("id in path and body differ");
    // "7:00" is stored as "07:00".
    if (rule.Trigger?.Time is { } time && AutomationEngine.TryParseTime(time, out var t))
        rule = rule with { Trigger = rule.Trigger with { Time = t.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) } };
    var previous = automations.Get(id);
    var settings = home.Current.Settings;
    if (AutomationValidation.Validate(rule, registry, previous, settings.Latitude is not null && settings.Longitude is not null) is { } error)
        return Bad(error);
    automations.Upsert(rule);
    try
    {
        // The snapshot is taken inside the store's lock, so concurrent saves always end with the newest rule set on disk.
        // Not cancellable: the rule is already live, so the save must finish (or fail and be rolled back).
        await store.SaveAsync(() => automations.Rules, CancellationToken.None);
    }
    catch (Exception ex)
    {
        log.LogError(ex, "Saving automation {Id} failed; rolled back", id);
        if (previous is null) automations.Remove(id); else automations.Upsert(previous);
        return Problem("the automation could not be saved; the hub's log has the details", 500);
    }
    bus.Publish(new AutomationsChangedEvent());
    return Results.Ok(RuleView(rule, automations, registry, home.Current.Settings));
});

api.MapDelete("/automations/{id}", async (string id, AutomationEngine automations, JsonAutomationStore store, IEventBus bus, ILogger<Program> log) =>
{
    var previous = automations.Get(id);
    if (previous is null || !automations.Remove(id)) return Results.NotFound();
    try
    {
        await store.SaveAsync(() => automations.Rules, CancellationToken.None);
    }
    catch (Exception ex)
    {
        log.LogError(ex, "Deleting automation {Id} failed; rolled back", id);
        automations.Upsert(previous);
        return Problem("the automation could not be deleted; the hub's log has the details", 500);
    }
    bus.Publish(new AutomationsChangedEvent());
    return Results.NoContent();
});

// ---- Home configuration: rooms, device names/placement, settings ----

api.MapGet("/home", (HomeConfigStore home) => home.Current);

api.MapPut("/home/settings", async (HomeSettingsPatch patch, HomeConfigStore home, CancellationToken ct) =>
{
    // Missing fields keep their current value.
    if (patch is null) return Bad("the request needs settings in its body");
    if (patch.TariffPerKwh is < 0 or > 1000 || patch.TariffPerKwh is double.NaN) return Bad("tariff out of range");
    if (patch.HomeName is not null && string.IsNullOrWhiteSpace(patch.HomeName)) return Bad("the home needs a name");
    if (patch.HomeName?.Trim().Length > MaxNameLength) return Bad($"the home name can be at most {MaxNameLength} characters");
    if (patch.Currency is not null && string.IsNullOrWhiteSpace(patch.Currency)) return Bad("currency must not be empty");
    if (patch.Latitude is < -90 or > 90 || patch.Latitude is double.NaN) return Bad("latitude must be between -90 and 90");
    if (patch.Longitude is < -180 or > 180 || patch.Longitude is double.NaN) return Bad("longitude must be between -180 and 180");
    if (patch.ClearLocation != true && (patch.Latitude is null) != (patch.Longitude is null))
        return Bad("set latitude and longitude together");
    string? timeZone = null;
    if (patch.TimeZone is not null && (timeZone = ToIanaZone(patch.TimeZone)) is null)
        return Bad($"unknown time zone '{patch.TimeZone}'");
    var cfg = await home.UpdateAsync(c => c with
    {
        Settings = c.Settings with
        {
            HomeName = patch.HomeName?.Trim() ?? c.Settings.HomeName,
            TariffPerKwh = patch.TariffPerKwh ?? c.Settings.TariffPerKwh,
            Currency = patch.Currency?.Trim() ?? c.Settings.Currency,
            TimeZone = timeZone ?? c.Settings.TimeZone,
            Latitude = patch.ClearLocation == true ? null : patch.Latitude ?? c.Settings.Latitude,
            Longitude = patch.ClearLocation == true ? null : patch.Longitude ?? c.Settings.Longitude,
        },
    }, ct);
    return Results.Ok(cfg.Settings);
});

api.MapPut("/rooms/{id}", async (string id, RoomRequest req, HomeConfigStore home, CancellationToken ct) =>
{
    if (req is null || string.IsNullOrWhiteSpace(req.Name)) return Bad("a room needs a name");
    var name = req.Name.Trim();
    if (name.Length > MaxNameLength) return Bad($"a room name can be at most {MaxNameLength} characters");
    string? duplicate = null;
    var cfg = await home.UpdateAsync(c =>
    {
        // Checked inside the update so two concurrent requests can't both create "Kitchen".
        if (c.Rooms.Any(r => r.Id != id && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            duplicate = name;
            return c;
        }
        var rooms = c.Rooms.Where(r => r.Id != id).ToList();
        var existing = c.Rooms.FirstOrDefault(r => r.Id == id);
        var order = req.Order ?? existing?.Order ?? (c.Rooms.Count == 0 ? 0 : c.Rooms.Max(r => r.Order) + 1);
        rooms.Add(new Room(id, name, req.Icon ?? existing?.Icon ?? "home", order));
        return c with { Rooms = rooms.OrderBy(r => r.Order).ToList() };
    }, ct);
    if (duplicate is not null) return Bad($"there is already a room called '{duplicate}'");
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
    if (patch is null) return Bad("the request needs device settings in its body");
    if (patch.Name?.Trim().Length > MaxNameLength) return Bad($"a device name can be at most {MaxNameLength} characters");
    if (patch.ComponentNames?.Values.Any(v => v?.Trim().Length > MaxNameLength) == true)
        return Bad($"a component name can be at most {MaxNameLength} characters");
    if (patch.RoomId is { Length: > 0 } roomId && home.Current.Rooms.All(r => r.Id != roomId))
        return Bad($"unknown room '{roomId}'");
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

// Automations that refer to a device (trigger, condition or action), so the UI can warn before forgetting it.
api.MapGet("/devices/{id}/usages", (string id, AutomationEngine automations)
    => automations.Rules.Where(r => r.ReferencedDevices().Contains(id)).Select(r => new AutomationUsage(r.Id, r.Name)).ToList());

// Forget a device: drop it from its adapter, the registry and the home config (name, room). Clients get device_removed.
// If the device is still online, its next message announces it again as a new, unadopted device (no restart needed).
// Automations that refer to it are kept; GET /api/automations lists the device under their missingDevices.
api.MapDelete("/devices/{id}", async (string id, HomeEngine engine, HomeConfigStore home, CancellationToken ct) =>
{
    var inConfig = home.Current.Devices.ContainsKey(id);
    var removed = await engine.ForgetDeviceAsync(id, ct);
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

// A 400 with a ProblemDetails body; "error" repeats the message for clients that read that field.
static IResult Bad(string message) => Problem(message, StatusCodes.Status400BadRequest);

static IResult Problem(string message, int status)
    => Results.Problem(detail: message, statusCode: status, title: status == 400 ? "Bad request" : null,
        extensions: (IDictionary<string, object?>)new Dictionary<string, object?> { ["error"] = message });

static JsonObject RuleView(AutomationRule rule, AutomationEngine automations, DeviceRegistry registry, HomeSettings settings)
{
    var node = JsonSerializer.SerializeToNode(rule, Json.Options)!.AsObject();
    // A sunrise/sunset rule that can't run because the home has no location.
    node["needsLocation"] = rule.Trigger?.Sun is not null && (settings.Latitude is null || settings.Longitude is null);
    if (automations.LastRunAt(rule.Id) is { } last) node["lastRunAt"] = last;
    node["missingDevices"] = new JsonArray(rule.ReferencedDevices().Where(d => registry.Get(d) is null).Select(d => (JsonNode?)d).ToArray());
    return node;
}

// Stores IANA ids ("Africa/Johannesburg"), which the analytics service (Python zoneinfo) understands; a Windows id
// ("South Africa Standard Time") is converted.
static string? ToIanaZone(string id)
{
    if (string.IsNullOrWhiteSpace(id)) return null;
    id = id.Trim();
    // The hub runs with invariant globalization (no ICU), where .NET can't convert Windows ids itself: common ones here.
    if (WindowsZones.TryGetValue(id, out var known)) return known;
    if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana)) return iana;
    if (!TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)) return null;
    if (zone.HasIanaId) return zone.Id;
    return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out iana) ? iana : null;
}

static TimeZoneInfo FindZone(string id)
{
    try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
    catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
}

app.Map("/ws", (HttpContext http, DeviceRegistry registry, IEventBus bus) => WebSocketHandler.HandleAsync(http, registry, bus, allowedOrigins));

// Unknown API routes are a JSON 404, never the UI page.
app.MapFallback("/api/{**rest}", (HttpContext http) => Results.NotFound(new { error = $"no API route {http.Request.Method} {http.Request.Path}" }));

// Single-page UI fallback when the UI is bundled into wwwroot.
if (Directory.Exists(Path.Combine(app.Environment.ContentRootPath, "wwwroot")))
    app.MapFallbackToFile("index.html", staticFiles);

// Make sure the automation engine subscribes at startup.
app.Services.GetRequiredService<AutomationEngine>();

await app.RunAsync();
return 0;

public sealed record CommandRequest(string Capability, JsonElement Value);
public sealed record HomeSettingsPatch(string? HomeName, double? TariffPerKwh, string? Currency, string? TimeZone,
    double? Latitude = null, double? Longitude = null, bool? ClearLocation = null);
public sealed record AutomationUsage(string Id, string Name);
public sealed record RoomRequest(string Name, string? Icon, int? Order);
public sealed record DeviceMetaPatch(string? Name, string? RoomId, string? Icon, bool? Adopted, bool? Favourite, Dictionary<string, string>? ComponentNames);
public sealed record EnergyDay(string Date, double Kwh);
public sealed record EnergyMeter(string DeviceId, string Name, double? PowerW, IReadOnlyList<EnergyDay> Days);

public partial class Program
{
    private static readonly Dictionary<string, string> WindowsZones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["South Africa Standard Time"] = "Africa/Johannesburg", ["UTC"] = "Etc/UTC", ["Coordinated Universal Time"] = "Etc/UTC",
        ["GMT Standard Time"] = "Europe/London", ["W. Europe Standard Time"] = "Europe/Berlin", ["Romance Standard Time"] = "Europe/Paris",
        ["Central Europe Standard Time"] = "Europe/Budapest", ["E. Africa Standard Time"] = "Africa/Nairobi",
        ["W. Central Africa Standard Time"] = "Africa/Lagos", ["Namibia Standard Time"] = "Africa/Windhoek",
        ["Mauritius Standard Time"] = "Indian/Mauritius", ["Egypt Standard Time"] = "Africa/Cairo",
        ["Eastern Standard Time"] = "America/New_York", ["Central Standard Time"] = "America/Chicago",
        ["Mountain Standard Time"] = "America/Denver", ["Pacific Standard Time"] = "America/Los_Angeles",
        ["AUS Eastern Standard Time"] = "Australia/Sydney", ["India Standard Time"] = "Asia/Kolkata",
        ["China Standard Time"] = "Asia/Shanghai", ["Tokyo Standard Time"] = "Asia/Tokyo", ["Arabian Standard Time"] = "Asia/Dubai",
    };

    /// <summary>Longest room, device or home name.</summary>
    public const int MaxNameLength = 60;
}
