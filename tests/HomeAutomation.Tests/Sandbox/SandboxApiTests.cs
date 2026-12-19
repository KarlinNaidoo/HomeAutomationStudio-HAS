extern alias sandbox;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using sandbox::HomeAutomation.Sandbox.World;
using SandboxProgram = sandbox::Program;

namespace HomeAutomation.Tests.Sandbox;

/// <summary>The sandbox HTTP API's input checks (no broker: devices just fail to reach MQTT).</summary>
public sealed class SandboxApiTests : IAsyncLifetime
{
    private WebApplicationFactory<SandboxProgram> _factory = null!;
    private HttpClient _http = null!;
    private string _dir = null!;

    public Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "has-sandbox-api-" + Guid.NewGuid().ToString("N")[..8]);
        _factory = new WebApplicationFactory<SandboxProgram>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Sandbox:DataPath", _dir);
            b.UseSetting("Sandbox:MqttHost", "127.0.0.1");
            b.UseSetting("Sandbox:MqttPort", "1");
            b.UseSetting("Sandbox:HubUrl", "http://127.0.0.1:1");
            b.UseSetting("Sandbox:AnalyticsUrl", "http://127.0.0.1:1");
        });
        _http = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private SandboxWorld World => (SandboxWorld)_factory.Services.GetService(typeof(SandboxWorld))!;

    private static object Draft(string board, string? firmware = null, object[]? parts = null)
        => new { name = "Api Test", roomId = "lounge", board, firmware, parts };

    [Fact]
    public async Task Unsupported_or_unknown_firmware_is_rejected()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync("/api/devices", Draft("esp32-devkit", "tasmota"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync("/api/devices", Draft("esp32-devkit", "bogus"))).StatusCode);
        var id = World.Devices.First(d => d.Config.Board == "esp32-c6").Config.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PatchAsJsonAsync($"/api/devices/{id}", new { firmware = "tasmota" })).StatusCode);
    }

    [Fact]
    public async Task Unknown_parts_are_rejected_and_options_are_clamped()
    {
        var bad = await _http.PostAsJsonAsync("/api/devices", Draft("esp32-c6", parts: [new { id = "x", part = "flux_capacitor", name = "X" }]));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("flux_capacitor", await bad.Content.ReadAsStringAsync());

        var ok = await _http.PostAsJsonAsync("/api/devices", Draft("esp32-c6", parts:
            [new { id = "strip", part = "ws2812b", name = "Strip", pins = new Dictionary<string, string> { ["data"] = "GPIO18" }, options = new Dictionary<string, double> { ["leds"] = 1e9, ["feeds"] = 1e6 } }]));
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var device = World.Devices.Single(d => d.Config.Name == "Api Test");
        Assert.Equal(2000, device.Config.Parts[0].Options["leds"]);
        Assert.Equal(64, device.Config.Parts[0].Options["feeds"]);

        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PatchAsJsonAsync($"/api/devices/{device.Config.Id}", new { supplyMa = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PatchAsJsonAsync($"/api/devices/{device.Config.Id}", new { supplyVolts = -5 })).StatusCode);
    }

    [Fact]
    public async Task Missing_required_fields_are_a_bad_request_with_an_explanation()
    {
        // A part without its required id.
        var noId = await _http.PostAsync("/api/devices", new StringContent("""{"name":"X","roomId":"lounge","board":"esp32-c6","parts":[{"part":"sht40","name":"C"}]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, noId.StatusCode);
        using (var doc = JsonDocument.Parse(await noId.Content.ReadAsStringAsync()))
            Assert.Contains("id", doc.RootElement.GetProperty("error").GetString());

        // A design check without the device's required fields (mac, roomId...).
        var check = await _http.PostAsync("/api/design/check", new StringContent("""{"board":"esp32-c6","parts":[]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, check.StatusCode);
        using (var doc = JsonDocument.Parse(await check.Content.ReadAsStringAsync()))
            Assert.StartsWith("Invalid request body", doc.RootElement.GetProperty("error").GetString());

        // No body at all.
        var empty = await _http.PostAsync("/api/devices", new StringContent("", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Contains("error", await empty.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Design_check_returns_per_rail_power_and_a_suggested_supply()
    {
        var res = await _http.PostAsJsonAsync("/api/design/check", new
        {
            id = "x", name = "Strip", roomId = "lounge", mac = "AABBCCDDEEFF", board = "esp32-c6", firmware = "esphome",
            supplyKind = "usb", supplyVolts = 5, supplyMa = 2000,
            parts = new[] { new { id = "strip", part = "ws2815", name = "Strip", pins = new Dictionary<string, string> { ["data"] = "GPIO18" }, options = new Dictionary<string, double> { ["leds"] = 120 } } },
        });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var s = doc.RootElement.GetProperty("suggestedSupply");
        Assert.Equal(12, s.GetProperty("volts").GetDouble());
        Assert.True(s.GetProperty("converters").GetArrayLength() > 0);
        Assert.True(doc.RootElement.GetProperty("power").GetProperty("rails").GetArrayLength() > 1);
    }

    [Fact]
    public async Task Malformed_action_body_is_a_bad_request_and_contacts_must_exist()
    {
        var hallway = World.Devices.First(d => d.Config.Name == "Hallway Sensor").Config.Id;
        var malformed = await _http.PostAsync($"/api/devices/{hallway}/actions/contact", new StringContent("{not json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        var unknown = await _http.PostAsJsonAsync($"/api/devices/{hallway}/actions/contact", new { part = "climate" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var ok = await _http.PostAsJsonAsync($"/api/devices/{hallway}/actions/contact", new { part = "front_door" });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
    }

    [Fact]
    public async Task Snapshots_never_contain_wifi_passwords_and_network_keeps_an_omitted_password()
    {
        var text = await _http.GetStringAsync("/api/world");
        Assert.DoesNotContain("sandbox-wifi", text);
        using var doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.GetProperty("network").GetProperty("hasPassword").GetBoolean());
        var dev = doc.RootElement.GetProperty("devices").EnumerateArray().First(d => d.GetProperty("config").GetProperty("name").GetString() == "Hallway Sensor");
        Assert.True(dev.GetProperty("config").GetProperty("hasWifiPassword").GetBoolean());
        Assert.True(dev.GetProperty("config").GetProperty("wifiMatchesRouter").GetBoolean());
        Assert.False(dev.GetProperty("config").TryGetProperty("wifiPassword", out _));

        Assert.Equal(HttpStatusCode.NoContent, (await _http.PutAsJsonAsync("/api/network", new { ssid = "HomeNet", routerOn = true })).StatusCode);
        Assert.Equal("sandbox-wifi", World.Config.Network.Password);
    }
}
