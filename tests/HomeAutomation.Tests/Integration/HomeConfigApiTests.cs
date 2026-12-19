using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomeAutomation.Simulator;
using HomeAutomation.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;

namespace HomeAutomation.Tests.Integration;

/// <summary>Rooms, device names, history and energy endpoints, with a stand-in analytics service.</summary>
public sealed class HomeConfigApiTests : IAsyncLifetime
{
    private TestBroker _broker = null!;
    private WebApplication _analytics = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private SimulatedHome _home = null!;
    private HttpClient _http = null!;
    private readonly string _data = Directory.CreateTempSubdirectory("has-test").FullName;
    private static readonly string Today = DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg")).DateTime).ToString("yyyy-MM-dd");

    public async Task InitializeAsync()
    {
        _broker = await TestBroker.StartAsync();

        var ab = WebApplication.CreateSlimBuilder();
        ab.WebHost.UseUrls("http://127.0.0.1:0");
        _analytics = ab.Build();
        _analytics.MapGet("/history/{device}/{cap}", (string device, string cap, double hours) =>
            Results.Json(new { device_id = device, capability = cap, points = new[] { new { time = "2026-12-18T10:00:00Z", value = 1.5 } } }));
        _analytics.MapGet("/energy/{device}/daily", (string device, int days, string tz) =>
            Results.Json(new { device_id = device, days = new[] { new { date = "2026-12-01", kwh = 1.0 }, new { date = Today, kwh = 2.0 } } }));
        await _analytics.StartAsync();
        var analyticsUrl = _analytics.Urls.First();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Gateway:Mqtt:Host", "127.0.0.1");
            b.UseSetting("Gateway:Mqtt:Port", _broker.Port.ToString());
            b.UseSetting("Gateway:DataPath", _data);
            b.UseSetting("Gateway:AnalyticsUrl", analyticsUrl);
        });
        _http = _factory.CreateClient();
        _home = new SimulatedHome();
        await _home.ConnectAllAsync("127.0.0.1", _broker.Port);
        await Wait.UntilAsync(async () => (await _http.GetFromJsonAsync<JsonElement>("/api/devices")).GetArrayLength() == 6, because: "gateway discovered devices");
    }

    [Fact]
    public async Task Home_config_starts_with_default_rooms_and_rand_tariff()
    {
        var home = await _http.GetFromJsonAsync<JsonElement>("/api/home");
        var rooms = home.GetProperty("rooms").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToList();
        Assert.Contains("kitchen", rooms);
        Assert.Equal("ZAR", home.GetProperty("settings").GetProperty("currency").GetString());
        Assert.Equal("Africa/Johannesburg", home.GetProperty("settings").GetProperty("timeZone").GetString());
    }

    [Fact]
    public async Task Rooms_can_be_created_renamed_and_deleted_and_persist()
    {
        var res = await _http.PutAsJsonAsync("/api/rooms/garage", new { name = "Garage", icon = "car" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        res = await _http.PutAsJsonAsync("/api/rooms/garage", new { name = "Workshop" });
        var room = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Workshop", room.GetProperty("name").GetString());
        Assert.Equal("car", room.GetProperty("icon").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/rooms/x", new { name = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/rooms/x", new { name = "KITCHEN" })).StatusCode);   // duplicate
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/rooms/x", new { name = new string('a', 61) })).StatusCode);
        var order = (await (await _http.PutAsJsonAsync("/api/rooms/shed", new { name = "Shed" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("order").GetInt32();
        var home0 = await _http.GetFromJsonAsync<JsonElement>("/api/home");
        Assert.Equal(home0.GetProperty("rooms").EnumerateArray().Max(r => r.GetProperty("order").GetInt32()), order);
        Assert.Equal(HttpStatusCode.OK, (await _http.PutAsJsonAsync("/api/rooms/shed", new { name = "shed" })).StatusCode);   // same room, new case

        await _http.PatchAsJsonAsync("/api/devices/tasmota:DC4F22A1B2C3", new { roomId = "garage" });
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync("/api/rooms/garage")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync("/api/rooms/garage")).StatusCode);

        var saved = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_data, "home.json"))).RootElement;
        var json = saved.ToString();
        Assert.DoesNotContain("garage", json);
    }

    [Fact]
    public async Task Devices_can_be_named_placed_in_rooms_and_adopted()
    {
        var res = await _http.PatchAsJsonAsync("/api/devices/tasmota:DC4F22A1B2C3",
            new { name = "Kettle plug", roomId = "kitchen", adopted = true, favourite = true, componentNames = new Dictionary<string, string> { ["relay"] = "Kettle" } });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var home = await _http.GetFromJsonAsync<JsonElement>("/api/home");
        var meta = home.GetProperty("devices").GetProperty("tasmota:DC4F22A1B2C3");
        Assert.Equal("Kettle plug", meta.GetProperty("name").GetString());
        Assert.Equal("kitchen", meta.GetProperty("roomId").GetString());
        Assert.True(meta.GetProperty("adopted").GetBoolean());
        Assert.True(meta.GetProperty("favourite").GetBoolean());

        // Empty room id clears it; partial patches leave the rest alone.
        res = await _http.PatchAsJsonAsync("/api/devices/tasmota:DC4F22A1B2C3", new { roomId = "" });
        meta = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(meta.TryGetProperty("roomId", out var r) && r.ValueKind == JsonValueKind.String);
        Assert.Equal("Kettle plug", meta.GetProperty("name").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PatchAsJsonAsync("/api/devices/tasmota:DC4F22A1B2C3", new { roomId = "attic" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PatchAsJsonAsync("/api/devices/nope:1", new { name = "x" })).StatusCode);
    }

    [Fact]
    public async Task Settings_validate_the_tariff()
    {
        var res = await _http.PutAsJsonAsync("/api/home/settings", new { homeName = "Naidoo Home", tariffPerKwh = 4.12, currency = "ZAR", timeZone = "Africa/Johannesburg" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(4.12, (await _http.GetFromJsonAsync<JsonElement>("/api/home")).GetProperty("settings").GetProperty("tariffPerKwh").GetDouble());
        res = await _http.PutAsJsonAsync("/api/home/settings", new { homeName = "x", tariffPerKwh = -1, currency = "ZAR", timeZone = "Africa/Johannesburg" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Settings_are_partial_and_validated()
    {
        var res = await _http.PutAsJsonAsync("/api/home/settings", new { homeName = "Beach House", tariffPerKwh = 2.5, currency = "ZAR", timeZone = "Africa/Johannesburg" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        res = await _http.PutAsJsonAsync("/api/home/settings", new { tariffPerKwh = 3.1 });
        var s = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Beach House", s.GetProperty("homeName").GetString());   // missing fields keep their value
        Assert.Equal(3.1, s.GetProperty("tariffPerKwh").GetDouble());
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/home/settings", new { timeZone = "Mars/Olympus" })).StatusCode);
        // Windows ids are stored as IANA ids, which the analytics service understands.
        res = await _http.PutAsJsonAsync("/api/home/settings", new { timeZone = "South Africa Standard Time" });
        Assert.Equal("Africa/Johannesburg", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("timeZone").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync("/api/home/settings", new { homeName = "  " })).StatusCode);
        Assert.Equal("Beach House", (await _http.GetFromJsonAsync<JsonElement>("/api/home")).GetProperty("settings").GetProperty("homeName").GetString());
    }

    [Fact]
    public async Task History_is_proxied_from_analytics()
    {
        var res = await _http.GetFromJsonAsync<JsonElement>("/api/history/tasmota:DC4F22D4E5F6/energy_power:measurement?hours=6");
        Assert.Equal(1.5, res.GetProperty("points")[0].GetProperty("value").GetDouble());
    }

    [Fact]
    public async Task Energy_summary_costs_today_in_rands()
    {
        await Wait.UntilAsync(async () => (await _http.GetFromJsonAsync<JsonElement>("/api/devices/tasmota:DC4F22D4E5F6"))
            .GetProperty("state").TryGetProperty("energy_total:measurement", out _), because: "POW reported its energy total");
        await _http.PutAsJsonAsync("/api/home/settings", new { homeName = "Home", tariffPerKwh = 3.0, currency = "ZAR", timeZone = "Africa/Johannesburg" });

        var e = await _http.GetFromJsonAsync<JsonElement>("/api/energy/summary?days=7");
        Assert.True(e.GetProperty("historyAvailable").GetBoolean());
        Assert.Equal(Today, e.GetProperty("today").GetString());
        var meters = e.GetProperty("meters").GetArrayLength();
        Assert.True(meters >= 1);
        Assert.Equal(2.0 * meters, e.GetProperty("todayKwh").GetDouble(), 3);
        Assert.Equal(6.0 * meters, e.GetProperty("todayCost").GetDouble(), 2);
        Assert.Equal("ZAR", e.GetProperty("currency").GetString());
    }

    public async Task DisposeAsync()
    {
        await _home.DisposeAsync();
        _http.Dispose();
        await _factory.DisposeAsync();
        await _analytics.DisposeAsync();
        await _broker.DisposeAsync();
    }
}

/// <summary>Without an analytics service the hub still works and says history is unavailable.</summary>
public sealed class NoAnalyticsTests : IAsyncLifetime
{
    private TestBroker _broker = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _broker = await TestBroker.StartAsync();
        var data = Directory.CreateTempSubdirectory("has-test").FullName;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Gateway:Mqtt:Host", "127.0.0.1");
            b.UseSetting("Gateway:Mqtt:Port", _broker.Port.ToString());
            b.UseSetting("Gateway:DataPath", data);
            b.UseSetting("Gateway:AnalyticsUrl", "");
        });
        _http = _factory.CreateClient();
    }

    [Fact]
    public async Task History_returns_503_and_energy_reports_unavailable()
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _http.GetAsync("/api/history/a:b/c:measurement")).StatusCode);
        var e = await _http.GetFromJsonAsync<JsonElement>("/api/energy/summary");
        Assert.False(e.GetProperty("historyAvailable").GetBoolean());
        Assert.Equal(0, e.GetProperty("todayKwh").GetDouble());
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
        await _broker.DisposeAsync();
    }
}
