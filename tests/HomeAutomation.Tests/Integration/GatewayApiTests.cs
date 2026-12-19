using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HomeAutomation.Simulator;
using HomeAutomation.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace HomeAutomation.Tests.Integration;

/// <summary>The real gateway process (HTTP API + WebSocket) against a broker full of simulated devices.</summary>
public sealed class GatewayApiTests : IAsyncLifetime
{
    private TestBroker _broker = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private SimulatedHome _home = null!;
    private HttpClient _http = null!;
    private readonly string _data = Directory.CreateTempSubdirectory("has-test").FullName;

    public async Task InitializeAsync()
    {
        _broker = await TestBroker.StartAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Gateway:Mqtt:Host", "127.0.0.1");
            b.UseSetting("Gateway:Mqtt:Port", _broker.Port.ToString());
            b.UseSetting("Gateway:DataPath", _data);
        });
        _http = _factory.CreateClient();
        _home = new SimulatedHome();
        await _home.ConnectAllAsync("127.0.0.1", _broker.Port);
        await Wait.UntilAsync(() => Devices().GetAwaiter().GetResult().GetArrayLength() == 6, because: "gateway discovered devices");
    }

    private async Task<JsonElement> Devices() => await _http.GetFromJsonAsync<JsonElement>("/api/devices");

    [Fact]
    public async Task Health_reports_healthy_adapters()
    {
        var res = await _http.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var j = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("healthy", j.GetProperty("status").GetString());
        Assert.True(j.GetProperty("mqttConnected").GetBoolean());
        Assert.Equal(6, j.GetProperty("devices").GetInt32());
        Assert.Equal("healthy", j.GetProperty("adapters").GetProperty("tasmota").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Lists_devices_with_capabilities_and_state()
    {
        var strip = await _http.GetFromJsonAsync<JsonElement>("/api/devices/mqtt:a0b1c2d3e4f5");
        Assert.Equal("led-strip", strip.GetProperty("descriptor").GetProperty("name").GetString());
        Assert.True(strip.GetProperty("online").GetBoolean());
        Assert.Equal("#ffffff", strip.GetProperty("state").GetProperty("led_strip:color_rgb").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/devices/nope")).StatusCode);
    }

    [Fact]
    public async Task Commands_via_http_reach_the_device()
    {
        var res = await _http.PostAsJsonAsync("/api/devices/mqtt:a0b1c2d3e4f5/commands", new { capability = "led_strip:color_rgb", value = "#00ff00" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        await Wait.UntilAsync(() => _home.LedStrip.Color == (0, 255, 0));

        res = await _http.PostAsJsonAsync("/api/devices/tasmota:DC4F22778899/commands", new { capability = "relay1:on_off", value = true });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        await Wait.UntilAsync(() => _home.Garden.Power(1));

        var bad = await _http.PostAsJsonAsync("/api/devices/tasmota:DC4F22112233/commands", new { capability = "light:brightness", value = 500 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("outside", await bad.Content.ReadAsStringAsync());
        var missing = await _http.PostAsJsonAsync("/api/devices/x:y/commands", new { capability = "a", value = true });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task WebSocket_streams_snapshot_then_live_events()
    {
        var ws = _factory.Server.CreateWebSocketClient();
        using var socket = await ws.ConnectAsync(new Uri(_factory.Server.BaseAddress, "ws"), CancellationToken.None);
        var snapshot = await ReceiveJson(socket);
        Assert.Equal("snapshot", snapshot.GetProperty("type").GetString());
        Assert.Equal(6, snapshot.GetProperty("devices").GetArrayLength());

        await _home.HallwaySensor.SetTemperatureAsync(26.4);
        while (true)
        {
            var evt = await ReceiveJson(socket);
            if (evt.GetProperty("type").GetString() == "state_changed"
                && evt.GetProperty("deviceId").GetString() == "mqtt:c6c6c6000001"
                && evt.GetProperty("changes").TryGetProperty("temperature:measurement", out var t))
            {
                Assert.Equal(26.4, t.GetDouble());
                break;
            }
        }
    }

    [Fact]
    public async Task Automations_are_validated_persisted_and_executed()
    {
        var rule = new
        {
            id = "hot-geyser",
            name = "Geyser off when hallway hot",
            trigger = new { deviceId = "mqtt:c6c6c6000001", capabilityId = "temperature:measurement", above = 30 },
            actions = new[] { new { deviceId = "tasmota:DC4F22D4E5F6", capabilityId = "relay:on_off", value = false } },
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/automations/other-id", rule)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.PutAsJsonAsync("/api/automations/hot-geyser", rule)).StatusCode);
        Assert.Contains("hot-geyser", await File.ReadAllTextAsync(Path.Combine(_data, "automations.json")));

        await _http.PostAsJsonAsync("/api/devices/tasmota:DC4F22D4E5F6/commands", new { capability = "relay:on_off", value = true });
        await Wait.UntilAsync(() => _home.Geyser.Power());
        await _home.HallwaySensor.SetTemperatureAsync(31);
        await Wait.UntilAsync(() => !_home.Geyser.Power(), because: "automation switched the geyser off");

        var list = await _http.GetFromJsonAsync<JsonElement>("/api/automations");
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync("/api/automations/hot-geyser")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync("/api/automations/hot-geyser")).StatusCode);
    }

    [Fact]
    public async Task WebSocket_rejects_foreign_origins_and_api_sends_no_wildcard_cors()
    {
        var evil = _factory.Server.CreateWebSocketClient();
        evil.ConfigureRequest = r => r.Headers.Origin = "http://evil.example";
        await Assert.ThrowsAnyAsync<Exception>(() => evil.ConnectAsync(new Uri(_factory.Server.BaseAddress, "ws"), CancellationToken.None));

        var same = _factory.Server.CreateWebSocketClient();
        same.ConfigureRequest = r => r.Headers.Origin = "http://localhost";
        using var socket = await same.ConnectAsync(new Uri(_factory.Server.BaseAddress, "ws"), CancellationToken.None);
        Assert.Equal("snapshot", (await ReceiveJson(socket)).GetProperty("type").GetString());

        var req = new HttpRequestMessage(HttpMethod.Get, "/api/devices");
        req.Headers.Add("Origin", "http://evil.example");
        var res = await _http.SendAsync(req);
        Assert.False(res.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Automations_with_unknown_ids_or_bad_timing_are_rejected()
    {
        object Rule(string triggerDevice = "mqtt:c6c6c6000001", int delayMs = 0, object? trigger = null) => new
        {
            id = "r1",
            trigger = trigger ?? new { deviceId = triggerDevice, capabilityId = "temperature:measurement", above = 30 },
            actions = new[] { new { deviceId = "tasmota:DC4F22D4E5F6", capabilityId = "relay:on_off", value = false, delayMs } },
        };
        var res = await _http.PutAsJsonAsync("/api/automations/r1", Rule(triggerDevice: "mqtt:nope"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("unknown device", await res.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/automations/r1", Rule(delayMs: -5))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/automations/r1",
            Rule(trigger: new { deviceId = "mqtt:c6c6c6000001", capabilityId = "temperature:measurement" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.PutAsJsonAsync("/api/automations/r1", Rule())).StatusCode);
        await _http.DeleteAsync("/api/automations/r1");
    }

    [Fact]
    public async Task Forgetting_a_device_removes_it_and_notifies_clients()
    {
        const string id = "tasmota:DC4F22A1B2C3";
        await _http.PatchAsJsonAsync($"/api/devices/{id}", new { name = "Kettle", roomId = "kitchen", adopted = true });
        var ws = _factory.Server.CreateWebSocketClient();
        using var socket = await ws.ConnectAsync(new Uri(_factory.Server.BaseAddress, "ws"), CancellationToken.None);
        await ReceiveJson(socket); // snapshot

        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"/api/devices/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/devices/{id}")).StatusCode);
        var home = await _http.GetFromJsonAsync<JsonElement>("/api/home");
        Assert.False(home.GetProperty("devices").TryGetProperty(id, out _));
        while (true)
        {
            var evt = await ReceiveJson(socket);
            if (evt.GetProperty("type").GetString() == "device_removed")
            {
                Assert.Equal(id, evt.GetProperty("deviceId").GetString());
                break;
            }
        }
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync($"/api/devices/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync("/api/devices/nope:1")).StatusCode);
    }

    private static async Task<JsonElement> ReceiveJson(WebSocket socket)
    {
        var buffer = new byte[256 * 1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await socket.ReceiveAsync(buffer, cts.Token);
            ms.Write(buffer, 0, r.Count);
        } while (!r.EndOfMessage);
        return JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray())).RootElement.Clone();
    }

    public async Task DisposeAsync()
    {
        await _home.DisposeAsync();
        await _factory.DisposeAsync();
        await _broker.DisposeAsync();
        Directory.Delete(_data, true);
    }
}
