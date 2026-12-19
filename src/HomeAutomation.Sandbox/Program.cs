using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HomeAutomation.Sandbox;
using HomeAutomation.Sandbox.World;

// Container liveness probe (the runtime image has no curl).
if (args is ["--healthcheck"])
{
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    try { return (await probe.GetAsync("http://127.0.0.1:8070/api/live")).IsSuccessStatusCode ? 0 : 1; }
    catch { return 1; }
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<SandboxOptions>(builder.Configuration.GetSection("Sandbox"));
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DictionaryKeyPolicy = null;
});
builder.Services.AddSingleton<SandboxWorld>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SandboxWorld>());
builder.Services.AddSingleton<HubProbe>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HubProbe>());
builder.Services.AddHttpClient("hub", c => c.Timeout = TimeSpan.FromSeconds(3));
// The UI is served from this service (and through the Vite proxy in development), so no cross-origin access is needed.
// Extra origins can be allowed explicitly with Sandbox__CorsOrigins (comma-separated).
var corsOrigins = (builder.Configuration["Sandbox:CorsOrigins"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (corsOrigins.Length > 0)
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod()));

// Bad request bodies (missing required fields, wrong types) throw so the middleware below can explain them.
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

var app = builder.Build();
app.Use(async (ctx, next) =>
{
    try
    {
        await next(ctx);
    }
    catch (BadHttpRequestException ex) when (!ctx.Response.HasStarted)
    {
        ctx.Response.Clear();
        ctx.Response.StatusCode = ex.StatusCode;
        var detail = ex.InnerException is JsonException je ? je.Message : ex.Message;
        await ctx.Response.WriteAsJsonAsync(new { error = $"Invalid request body: {detail}" });
    }
});
if (corsOrigins.Length > 0) app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
// index.html must always be revalidated so a deploy can't leave people on an old bundle; Vite's hashed /assets/* never change.
var staticFiles = new StaticFileOptions { OnPrepareResponse = ctx => StaticCache.Apply(ctx.Context, ctx.File.Name) };
app.UseDefaultFiles();
app.UseStaticFiles(staticFiles);

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DictionaryKeyPolicy = null };
json.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
var api = app.MapGroup("/api");

api.MapGet("/live", () => Results.Ok(new { status = "alive" }));

api.MapGet("/world", async (SandboxWorld w, HubProbe p, CancellationToken ct)
    => Results.Json(await w.ReadAsync(() => JsonSerializer.SerializeToElement(Snapshot.World(w, p), json), ct), json));

api.MapGet("/catalog", () => Results.Json(new { boards = Catalog.Boards, parts = Catalog.Parts, supplies = Circuit.Supplies }, json));

api.MapPost("/design/check", (DeviceConfig d, SandboxWorld w) =>
{
    var board = Catalog.Board(d.Board ?? "");
    if (board is null) return Results.BadRequest(new { error = "Pick a board." });
    d.Parts ??= [];
    if (SandboxWorld.CheckParts(d.Parts, board) is { } partError) return Results.BadRequest(new { error = partError });
    d.SupplyMa = Math.Clamp(d.SupplyMa, 1, 100_000);
    d.SupplyVolts = double.IsFinite(d.SupplyVolts) ? Math.Clamp(d.SupplyVolts, 1, 400) : 5;
    var plan = Circuit.Plan(d);
    var power = DeviceDesign.Power(d, plan);
    return Results.Json(new
    {
        issues = DeviceDesign.Validate(d, plan),
        power,
        suggestedSupply = power.SuggestedSupply,
        circuit = plan,
        entities = DeviceDesign.Entities(d).Select(e => new { e.ObjectId, e.Key, e.Name, kind = e.Entity.Kind.ToString(), e.Entity.Unit, e.Entity.DeviceClass }),
        config = DeviceDesign.FirmwareConfig(d, w.Config.Network, w.Config.Rooms.FirstOrDefault(r => r.Id == d.RoomId)?.Name),
    }, json);
});

api.MapGet("/devices/{id}", async (string id, SandboxWorld w, CancellationToken ct)
    => w.Device(id) is { } d ? Results.Json(await w.ReadAsync(() => JsonSerializer.SerializeToElement(Snapshot.Device(d, w), json), ct), json) : Results.NotFound());

api.MapGet("/devices/{id}/circuit", async (string id, SandboxWorld w, CancellationToken ct)
    => w.Device(id) is { } d ? Results.Json(await w.ReadAsync(() => JsonSerializer.SerializeToElement(new { plan = d.Design.Plan, live = d.Circuit }, json), ct), json) : Results.NotFound());

api.MapGet("/devices/{id}/serial", (string id, SandboxWorld w) => w.Device(id) is { } d ? Results.Json(d.SerialTail(1500), json) : Results.NotFound());

api.MapGet("/devices/{id}/firmware", async (string id, SandboxWorld w, CancellationToken ct)
    => w.Device(id) is { } d ? Results.Text(await w.ReadAsync(() => DeviceDesign.FirmwareConfig(d.Config, w.Config.Network, w.Config.Rooms.FirstOrDefault(r => r.Id == d.Config.RoomId)?.Name), ct), "text/yaml") : Results.NotFound());

api.MapPost("/devices", async (DeviceDraft draft, SandboxWorld w) =>
{
    var (device, error) = await w.WithLock(() =>
    {
        var (d, e) = w.AddDevice(draft);
        return (d is null ? null : Snapshot.Config(d, w.Config.Network), e);
    });
    return error is null ? Results.Json(device, json, statusCode: 201) : Results.BadRequest(new { error });
});

api.MapPatch("/devices/{id}", async (string id, DeviceDraft draft, SandboxWorld w) =>
{
    var error = await w.WithLock(() => w.UpdateDevice(id, draft));
    return error is null ? Results.NoContent() : Results.BadRequest(new { error });
});

api.MapDelete("/devices/{id}", async (string id, SandboxWorld w)
    => await w.RemoveDeviceAsync(id) ? Results.NoContent() : Results.NotFound());

api.MapPost("/devices/{id}/actions/{action}", async (string id, string action, HttpRequest req, SandboxWorld w) =>
{
    if (w.Device(id) is not { } d) return Results.NotFound();
    Dictionary<string, string>? args = null;
    // Read whatever body there is (Content-Length or chunked), up to 16 KB.
    if (req.ContentLength is null or > 0)
    {
        if (req.ContentLength > 16_384) return Results.BadRequest(new { error = "Request body too large." });
        using var reader = new StreamReader(req.Body);
        var buffer = new char[16_385];
        var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
        if (read > 16_384) return Results.BadRequest(new { error = "Request body too large." });
        var body = new string(buffer, 0, read);
        if (!string.IsNullOrWhiteSpace(body))
        {
            try { args = JsonSerializer.Deserialize<Dictionary<string, string>>(body, json); }
            catch (JsonException) { return Results.BadRequest(new { error = "The body must be a JSON object of strings, e.g. {\"part\": \"front_door\"}." }); }
        }
    }
    var error = await w.WithLock(() => d.Act(action, args, w.Env));
    return error is null ? Results.NoContent() : Results.BadRequest(new { error });
});

api.MapPut("/network", async (NetworkUpdate n, SandboxWorld w) =>
{
    if (string.IsNullOrWhiteSpace(n.Ssid)) return Results.BadRequest(new { error = "The network needs a name." });
    if (n.Ssid.Trim().Length > 32) return Results.BadRequest(new { error = "A Wi-Fi network name is at most 32 characters." });
    if (n.Password is { Length: > 64 }) return Results.BadRequest(new { error = "A Wi-Fi password is at most 64 characters." });
    await w.WithLock(() =>
    {
        var c = w.Config.Network;
        c.Ssid = n.Ssid.Trim();
        if (n.Password is not null) c.Password = n.Password; // missing = keep the current password (it is never sent to the UI)
        if (n.RouterOn is { } on) c.RouterOn = on;
        if (n.BrokerReachable is { } br) c.BrokerReachable = br;
        if (n.Flaky is { } fl) c.Flaky = fl;
        if (n.InterferenceDb is { } db) c.InterferenceDb = Math.Clamp(db, 0, 40);
        return true;
    });
    return Results.NoContent();
});

api.MapPut("/sim", async (SimSettings s, SandboxWorld w) =>
{
    await w.WithLock(() =>
    {
        if (s.Speed is { } sp && double.IsFinite(sp)) w.Config.Speed = Math.Clamp(sp, 1, 3600);
        if (s.Paused is { } pa) w.Config.Paused = pa;
        if (s.People is { } pe) w.Config.People = Math.Clamp(pe, 0, 8);
        if (s.Hour is { } h && double.IsFinite(h))
        {
            var local = w.Env.SimNow;
            w.Env.SimNow = new DateTimeOffset(local.Date, local.Offset).AddHours(Math.Clamp(h, 0, 23.99));
        }
        return true;
    });
    return Results.NoContent();
});

api.MapPost("/rooms", async (RoomConfig room, SandboxWorld w) =>
{
    var error = await w.WithLock(() => w.AddRoom(room));
    return error is null ? Results.Json(room, json, statusCode: 201) : Results.BadRequest(new { error });
});

api.MapPatch("/rooms/{id}", async (string id, RoomPatch p, SandboxWorld w) =>
{
    var ok = await w.WithLock(() =>
    {
        var r = w.Config.Rooms.FirstOrDefault(x => x.Id == id);
        if (r is null) return false;
        if (!string.IsNullOrWhiteSpace(p.Name)) r.Name = p.Name.Trim()[..Math.Min(64, p.Name.Trim().Length)];
        if (p.Signal is { } s) r.Signal = Math.Clamp(s, -100, -30);
        if (p.Insulation is { } i && double.IsFinite(i)) r.Insulation = Math.Clamp(i, 0, 1);
        if (p.WindowLux is { } l && double.IsFinite(l)) r.WindowLux = Math.Clamp(l, 0, 100000);
        if (p.X is { } x) r.X = Math.Clamp(x, -48, 96);
        if (p.Y is { } y) r.Y = Math.Clamp(y, -48, 96);
        if (p.W is { } ww) r.W = Math.Clamp(ww, 1, 48);
        if (p.H is { } hh) r.H = Math.Clamp(hh, 1, 48);
        return true;
    });
    return ok ? Results.NoContent() : Results.NotFound();
});

api.MapDelete("/rooms/{id}", async (string id, SandboxWorld w) =>
{
    var error = await w.WithLock(() => w.RemoveRoom(id));
    return error is null ? Results.NoContent() : Results.BadRequest(new { error });
});

api.MapPost("/rooms/{id}/walk", async (string id, SandboxWorld w) =>
{
    await w.WithLock(() => { w.Env.WalkInto(id, DateTimeOffset.UtcNow); return true; });
    return Results.NoContent();
});

api.MapPost("/reset", async (SandboxWorld w) =>
{
    await w.ResetAsync();
    return Results.NoContent();
});

// Live feed: world snapshot twice a second plus every serial line and MQTT packet since the client's last one.
app.Map("/ws", async (HttpContext http, SandboxWorld w, HubProbe p, ILogger<SandboxWorld> log) =>
{
    if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = 400; return; }
    using var ws = await http.WebSockets.AcceptWebSocketAsync();
    var ct = http.RequestAborted;
    long seq = Math.Max(0, w.FeedHead - 1500);
    var tick = 0;
    var receive = Task.Run(async () =>
    {
        var buf = new byte[256];
        try { while (ws.State == WebSocketState.Open) { var r = await ws.ReceiveAsync(buf, ct); if (r.MessageType == WebSocketMessageType.Close) break; } }
        catch { }
    }, ct);
    try
    {
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested && !receive.IsCompleted)
        {
            try
            {
                var feed = w.FeedSince(seq, 1500);
                if (feed.Count > 0) seq = feed[^1].Seq;
                JsonElement? world = tick++ % 2 == 0 ? await w.ReadAsync(() => JsonSerializer.SerializeToElement(Snapshot.World(w, p), json), ct) : null;
                if (world is not null || feed.Count > 0)
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new { world, feed }, json);
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or WebSocketException))
            {
                // One bad snapshot must not end the live feed.
                log.LogWarning(ex, "Live feed snapshot failed");
            }
            await Task.Delay(250, ct);
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
});

if (Directory.Exists(Path.Combine(app.Environment.ContentRootPath, "wwwroot")))
    app.MapFallbackToFile("index.html", staticFiles);

await app.RunAsync();
return 0;

/// <summary>PUT /api/network body; omitted fields keep their current value (the password is never sent to the UI).</summary>
public sealed record NetworkUpdate(string? Ssid, string? Password, bool? RouterOn, bool? BrokerReachable, bool? Flaky, int? InterferenceDb);

public sealed record SimSettings(double? Speed, bool? Paused, int? People, double? Hour);

public sealed record RoomPatch(string? Name, int? Signal, double? Insulation, double? WindowLux, int? X, int? Y, int? W, int? H);

public partial class Program;

/// <summary>Cache headers for the UI bundle.</summary>
public static class StaticCache
{
    public static void Apply(HttpContext ctx, string fileName)
    {
        var headers = ctx.Response.Headers;
        // HTML first: a missing /assets/* file falls back to index.html, which must never be cached as immutable.
        if (fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            headers.CacheControl = "no-cache";
        else if (ctx.Request.Path.StartsWithSegments("/assets", StringComparison.OrdinalIgnoreCase))
            headers.CacheControl = "public, max-age=31536000, immutable";
    }
}
