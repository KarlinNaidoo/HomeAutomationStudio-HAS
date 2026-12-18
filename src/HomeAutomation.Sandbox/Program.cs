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
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseDefaultFiles();
app.UseStaticFiles();

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DictionaryKeyPolicy = null };
json.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
var api = app.MapGroup("/api");

api.MapGet("/live", () => Results.Ok(new { status = "alive" }));

api.MapGet("/world", (SandboxWorld w, HubProbe p) => Results.Json(Snapshot.World(w, p), json));

api.MapGet("/catalog", () => Results.Json(new { boards = Catalog.Boards, parts = Catalog.Parts, supplies = Circuit.Supplies }, json));

api.MapPost("/design/check", (DeviceConfig d, SandboxWorld w) => Results.Json(new
{
    issues = DeviceDesign.Validate(d),
    power = DeviceDesign.Power(d),
    circuit = Circuit.Plan(d),
    entities = DeviceDesign.Entities(d).Select(e => new { e.ObjectId, e.Name, kind = e.Entity.Kind.ToString(), e.Entity.Unit, e.Entity.DeviceClass }),
    config = DeviceDesign.FirmwareConfig(d, w.Config.Network),
}, json));

api.MapGet("/devices/{id}", (string id, SandboxWorld w) => w.Device(id) is { } d ? Results.Json(Snapshot.Device(d, w), json) : Results.NotFound());

api.MapGet("/devices/{id}/circuit", (string id, SandboxWorld w)
    => w.Device(id) is { } d ? Results.Json(new { plan = Circuit.Plan(d.Config), live = d.Circuit }, json) : Results.NotFound());

api.MapGet("/devices/{id}/serial", (string id, SandboxWorld w) => w.Device(id) is { } d ? Results.Json(d.SerialTail(1500), json) : Results.NotFound());

api.MapGet("/devices/{id}/firmware", (string id, SandboxWorld w)
    => w.Device(id) is { } d ? Results.Text(DeviceDesign.FirmwareConfig(d.Config, w.Config.Network), "text/yaml") : Results.NotFound());

api.MapPost("/devices", async (DeviceDraft draft, SandboxWorld w) =>
{
    var (device, error) = await w.WithLock(() => w.AddDevice(draft));
    return error is null ? Results.Json(device, json, statusCode: 201) : Results.BadRequest(new { error });
});

api.MapPatch("/devices/{id}", async (string id, DeviceDraft draft, SandboxWorld w) =>
{
    var error = await w.WithLockAsync(() => w.UpdateDeviceAsync(id, draft));
    return error is null ? Results.NoContent() : Results.BadRequest(new { error });
});

api.MapDelete("/devices/{id}", async (string id, SandboxWorld w)
    => await w.WithLockAsync(() => w.RemoveDeviceAsync(id)) ? Results.NoContent() : Results.NotFound());

api.MapPost("/devices/{id}/actions/{action}", async (string id, string action, HttpRequest req, SandboxWorld w) =>
{
    if (w.Device(id) is not { } d) return Results.NotFound();
    Dictionary<string, string>? args = null;
    if (req.ContentLength > 0) args = await req.ReadFromJsonAsync<Dictionary<string, string>>();
    var error = await w.WithLockAsync(() => d.ActAsync(action, args, w.Env));
    return error is null ? Results.NoContent() : Results.BadRequest(new { error });
});

api.MapPut("/network", async (NetworkConfig n, SandboxWorld w) =>
{
    if (string.IsNullOrWhiteSpace(n.Ssid)) return Results.BadRequest(new { error = "The network needs a name." });
    await w.WithLock(() =>
    {
        var c = w.Config.Network;
        c.Ssid = n.Ssid.Trim();
        c.Password = n.Password;
        c.RouterOn = n.RouterOn;
        c.BrokerReachable = n.BrokerReachable;
        c.Flaky = n.Flaky;
        c.InterferenceDb = Math.Clamp(n.InterferenceDb, 0, 40);
        return true;
    });
    return Results.NoContent();
});

api.MapPut("/sim", async (SimSettings s, SandboxWorld w) =>
{
    await w.WithLock(() =>
    {
        if (s.Speed is { } sp) w.Config.Speed = Math.Clamp(sp, 1, 3600);
        if (s.Paused is { } pa) w.Config.Paused = pa;
        if (s.People is { } pe) w.Config.People = Math.Clamp(pe, 0, 8);
        if (s.Hour is { } h)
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
        if (!string.IsNullOrWhiteSpace(p.Name)) r.Name = p.Name.Trim();
        if (p.Signal is { } s) r.Signal = Math.Clamp(s, -100, -30);
        if (p.Insulation is { } i) r.Insulation = Math.Clamp(i, 0, 1);
        if (p.WindowLux is { } l) r.WindowLux = Math.Clamp(l, 0, 100000);
        if (p.X is { } x) r.X = x;
        if (p.Y is { } y) r.Y = y;
        if (p.W is { } ww) r.W = Math.Max(1, ww);
        if (p.H is { } hh) r.H = Math.Max(1, hh);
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
    await w.WithLockAsync(async () =>
    {
        foreach (var d in w.Devices.ToList()) await w.RemoveDeviceAsync(d.Config.Id);
        var fresh = DefaultWorld.Create();
        w.Config.Rooms.Clear();
        w.Config.Rooms.AddRange(fresh.Rooms);
        w.Config.Network.Ssid = fresh.Network.Ssid;
        w.Config.Network.Password = fresh.Network.Password;
        w.Config.Network.RouterOn = true;
        w.Config.Network.BrokerReachable = true;
        w.Config.Network.Flaky = false;
        w.Config.Network.InterferenceDb = 0;
        w.Config.People = fresh.People;
        w.Config.Speed = fresh.Speed;
        w.Config.Paused = false;
        foreach (var d in fresh.Devices) w.AddExisting(d);
        return true;
    });
    return Results.NoContent();
});

// Live feed: world snapshot twice a second plus every serial line and MQTT packet since the client's last one.
app.Map("/ws", async (HttpContext http, SandboxWorld w, HubProbe p) =>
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
            var feed = w.FeedSince(seq, 1500);
            if (feed.Count > 0) seq = feed[^1].Seq;
            object? world = tick++ % 2 == 0 ? Snapshot.World(w, p) : null;
            if (world is not null || feed.Count > 0)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { world, feed }, json);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
            await Task.Delay(250, ct);
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
});

if (Directory.Exists(Path.Combine(app.Environment.ContentRootPath, "wwwroot")))
    app.MapFallbackToFile("index.html");

await app.RunAsync();
return 0;

public sealed record SimSettings(double? Speed, bool? Paused, int? People, double? Hour);

public sealed record RoomPatch(string? Name, int? Signal, double? Insulation, double? WindowLux, int? X, int? Y, int? W, int? H);

public partial class Program;
