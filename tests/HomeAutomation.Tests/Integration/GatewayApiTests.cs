using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    [Fact]
    public async Task Unknown_api_routes_are_json_404_and_bad_json_gets_problem_details()
    {
        var res = await _http.GetAsync("/api/nope/really");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("json", res.Content.Headers.ContentType?.MediaType);

        res = await _http.PutAsync("/api/automations/x", new StringContent("{\"id\": \"x\",", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var problem = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("error").GetString()));

        res = await _http.PutAsJsonAsync("/api/automations/r1", new
        {
            id = "r1",
            trigger = new { deviceId = "mqtt:c6c6c6000001", capabilityId = "temperature:measurement", above = 30 },
            actions = new[] { new { deviceId = "mqtt:a0b1c2d3e4f5", capabilityId = "led_strip:brightness", value = "banana" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("expected a number", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Motion_changes_reach_the_live_feed()
    {
        var ws = _factory.Server.CreateWebSocketClient();
        using var socket = await ws.ConnectAsync(new Uri(_factory.Server.BaseAddress, "ws"), CancellationToken.None);
        await ReceiveJson(socket); // snapshot
        await _home.HallwaySensor.SetMotionAsync(true);
        while (true)
        {
            var evt = await ReceiveJson(socket);
            if (evt.GetProperty("type").GetString() == "state_changed"
                && evt.GetProperty("changes").TryGetProperty("motion:binary_state", out var v))
            {
                Assert.True(v.GetBoolean());
                break;
            }
        }
    }

    [Fact]
    public async Task Schedule_rules_validate_and_report_usage_missing_devices_and_last_run()
    {
        object Schedule(object trigger) => new
        {
            id = "geyser",
            name = "Geyser timer",
            trigger,
            actions = new object[]
            {
                new { deviceId = "tasmota:DC4F22D4E5F6", capabilityId = "relay:on_off", value = true },
                new { deviceId = "tasmota:DC4F22D4E5F6", capabilityId = "relay:on_off", value = false, delayMs = 7_200_000 },
            },
        };
        async Task<HttpStatusCode> Put(object trigger) => (await _http.PutAsJsonAsync("/api/automations/geyser", Schedule(trigger))).StatusCode;
        Assert.Equal(HttpStatusCode.BadRequest, await Put(new { time = "25:00" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Put(new { time = "04:00", days = new[] { 7 } }));
        Assert.Equal(HttpStatusCode.BadRequest, await Put(new { time = "04:00", deviceId = "mqtt:c6c6c6000001", capabilityId = "temperature:measurement" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Put(new { sun = "sunset", offsetMinutes = -30 }));   // no location yet
        Assert.Equal(HttpStatusCode.OK, await Put(new { deviceId = "", capabilityId = "", time = "04:00", days = new[] { 1, 2, 3, 4, 5 } }));
        await _http.PutAsJsonAsync("/api/home/settings", new { latitude = -26.2, longitude = 28.05 });
        Assert.Equal(HttpStatusCode.OK, await Put(new { sun = "sunset", offsetMinutes = -30 }));
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/home/settings", new { latitude = 91 })).StatusCode);
        var cleared = await (await _http.PutAsJsonAsync("/api/home/settings", new { clearLocation = true })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(cleared.TryGetProperty("latitude", out _));
        await _http.PutAsJsonAsync("/api/home/settings", new { latitude = -26.2, longitude = 28.05 });

        var usages = await _http.GetFromJsonAsync<JsonElement>("/api/devices/tasmota:DC4F22D4E5F6/usages");
        Assert.Equal("geyser", Assert.Single(usages.EnumerateArray()).GetProperty("id").GetString());
        Assert.Empty((await _http.GetFromJsonAsync<JsonElement>("/api/devices/mqtt:a0b1c2d3e4f5/usages")).EnumerateArray());

        // Forget the geyser: the rule stays, flags the missing device, and can still be paused.
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync("/api/devices/tasmota:DC4F22D4E5F6")).StatusCode);
        var rule = (await _http.GetFromJsonAsync<JsonElement>("/api/automations"))[0];
        Assert.Equal(["tasmota:DC4F22D4E5F6"], rule.GetProperty("missingDevices").EnumerateArray().Select(e => e.GetString()));
        Assert.False(rule.TryGetProperty("lastRunAt", out _));
        var paused = JsonNode.Parse(rule.GetRawText())!.AsObject();
        paused["enabled"] = false;
        paused.Remove("missingDevices");
        Assert.Equal(HttpStatusCode.OK, (await _http.PutAsJsonAsync("/api/automations/geyser", paused)).StatusCode);
        paused["actions"]![0]!["value"] = false; // a real change still needs the device
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/automations/geyser", paused)).StatusCode);
    }

    [Fact]
    public async Task Round3_api_fixes()
    {
        // Health names the time zone and whether the hub knows it.
        var health = await _http.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.Equal("Africa/Johannesburg", health.GetProperty("timeZone").GetProperty("id").GetString());
        Assert.True(health.GetProperty("timeZone").GetProperty("valid").GetBoolean());

        // Latitude and longitude come together.
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/home/settings", new { latitude = -26.2 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/home/settings", new { longitude = 28.05 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.PutAsJsonAsync("/api/home/settings", new { latitude = -26.2, longitude = 28.05 })).StatusCode);

        // "7:00" is stored as "07:00".
        object Rule(object trigger, object? value = null) => new
        {
            id = "r3", name = "Round 3", trigger,
            actions = new[] { new { deviceId = "tasmota:DC4F22D4E5F6", capabilityId = "relay:on_off", value = value ?? true } },
        };
        var saved = await (await _http.PutAsJsonAsync("/api/automations/r3", Rule(new { time = "7:00" }))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("07:00", saved.GetProperty("trigger").GetProperty("time").GetString());
        Assert.False(saved.GetProperty("needsLocation").GetBoolean());

        // Updating an existing rule with an action that has no value: a 400 that says so, not an empty 500.
        var noValue = new { id = "r3", trigger = new { time = "07:00" }, actions = new[] { new { deviceId = "tasmota:DC4F22D4E5F6", capabilityId = "relay:on_off" } } };
        var res = await _http.PutAsJsonAsync("/api/automations/r3", noValue);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("needs a value", await res.Content.ReadAsStringAsync());

        // A sun rule can still be paused and renamed after the location is cleared, and is flagged.
        Assert.Equal(HttpStatusCode.OK, (await _http.PutAsJsonAsync("/api/automations/r3", Rule(new { sun = "sunset" }))).StatusCode);
        await _http.PutAsJsonAsync("/api/home/settings", new { clearLocation = true });
        var rule = (await _http.GetFromJsonAsync<JsonElement>("/api/automations")).EnumerateArray().Single(r => r.GetProperty("id").GetString() == "r3");
        Assert.True(rule.GetProperty("needsLocation").GetBoolean());
        var paused = JsonNode.Parse(rule.GetRawText())!.AsObject();
        paused["enabled"] = false;
        paused["name"] = "Paused";
        Assert.Equal(HttpStatusCode.OK, (await _http.PutAsJsonAsync("/api/automations/r3", paused)).StatusCode);
        paused["trigger"]!["offsetMinutes"] = 10; // a real change still needs the location
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/automations/r3", paused)).StatusCode);
    }

    [Fact]
    public async Task Forgotten_device_comes_back_as_new_on_its_next_message()
    {
        const string id = "mqtt:c6c6c6000001";
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"/api/devices/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/devices/{id}")).StatusCode);
        await _home.HallwaySensor.SetTemperatureAsync(23.5);
        await Wait.UntilAsync(async () => (await _http.GetAsync($"/api/devices/{id}")).StatusCode == HttpStatusCode.OK,
            because: "the device re-announced itself without a restart");
    }

    [Fact]
    public async Task Last_run_is_reported_after_a_rule_fires()
    {
        await _http.PutAsJsonAsync("/api/automations/hot", new
        {
            id = "hot",
            trigger = new { deviceId = "mqtt:c6c6c6000001", capabilityId = "temperature:measurement", above = 30 },
            actions = new[] { new { deviceId = "tasmota:DC4F22D4E5F6", capabilityId = "relay:on_off", value = false } },
        });
        await _home.HallwaySensor.SetTemperatureAsync(20);
        await _home.HallwaySensor.SetTemperatureAsync(31);
        await Wait.UntilAsync(async () => (await _http.GetFromJsonAsync<JsonElement>("/api/automations"))[0].TryGetProperty("lastRunAt", out _));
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
