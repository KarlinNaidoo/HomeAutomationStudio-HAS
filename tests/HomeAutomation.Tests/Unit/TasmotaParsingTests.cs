using System.Text.Json.Nodes;
using HomeAutomation.Adapters.Mqtt;
using HomeAutomation.Core.Model;
using HomeAutomation.Tests.Infrastructure;

namespace HomeAutomation.Tests.Unit;

public class TasmotaParsingTests
{
    private const string Dual = """
        {"ip":"10.0.0.9","dn":"Garden","fn":["Pump","Lights",null,null,null,null,null,null],"hn":"garden-1234","mac":"dc4f22778899",
         "md":"Sonoff Dual R2","ofln":"Offline","onln":"Online","sw":"14.4.1","t":"sonoff_garden","ft":"%prefix%/%topic%/",
         "tp":["cmnd","stat","tele"],"rl":[1,1,0,0,0,0,0,0],"lt_st":0}
        """;

    [Fact]
    public void Parses_native_discovery_config()
    {
        var d = TasmotaAdapter.ParseConfig(Dual)!;
        Assert.Equal("DC4F22778899", d.Mac);
        Assert.Equal("Garden", d.Name);
        Assert.Equal(2, d.PowerCount);
        Assert.Equal("cmnd/sonoff_garden/POWER2", d.CommandTopic(d.PowerKey(2)));
        Assert.Equal("tele/sonoff_garden/LWT", d.TeleTopic("LWT"));
        Assert.Equal("stat/sonoff_garden/RESULT", d.StatTopic("RESULT"));
    }

    [Fact]
    public void Custom_full_topic_is_honoured()
    {
        var d = TasmotaAdapter.ParseConfig(Dual.Replace("%prefix%/%topic%/", "home/%topic%/%prefix%/"))!;
        Assert.Equal("home/sonoff_garden/cmnd/POWER1", d.CommandTopic("POWER1"));
    }

    [Fact]
    public void Single_relay_uses_plain_POWER_key()
    {
        var d = TasmotaAdapter.ParseConfig(Dual.Replace("[1,1,0", "[1,0,0"))!;
        Assert.Equal("POWER", d.PowerKey(1));
        var s = TasmotaAdapter.ParseState(d, JsonNode.Parse("""{"POWER":"ON"}""")!.AsObject());
        Assert.Equal(true, s["relay:on_off"]);
    }

    [Fact]
    public void Multi_relay_state_maps_each_output()
    {
        var d = TasmotaAdapter.ParseConfig(Dual)!;
        var s = TasmotaAdapter.ParseState(d, JsonNode.Parse("""{"POWER1":"ON","POWER2":"OFF"}""")!.AsObject());
        Assert.Equal(true, s["relay1:on_off"]);
        Assert.Equal(false, s["relay2:on_off"]);
    }

    [Fact]
    public void Rgb_light_state_parses_dimmer_and_colour()
    {
        var d = TasmotaAdapter.ParseConfig(Dual.Replace("[1,1,0", "[2,0,0").Replace("\"lt_st\":0", "\"lt_st\":3"))!;
        var s = TasmotaAdapter.ParseState(d, JsonNode.Parse("""{"POWER":"ON","Dimmer":40,"Color":"255,128,0"}""")!.AsObject());
        Assert.Equal(true, s["light:on_off"]);
        Assert.Equal(40.0, s["light:brightness"]);
        Assert.Equal(new RgbColor(255, 128, 0), s["light:color_rgb"]);
        var hex = TasmotaAdapter.ParseState(d, JsonNode.Parse("""{"Color":"00FF10"}""")!.AsObject());
        Assert.Equal(new RgbColor(0, 255, 16), hex["light:color_rgb"]);
    }

    [Fact]
    public void Flattens_energy_sensors()
    {
        var values = TasmotaAdapter.FlattenSensors(JsonNode.Parse("""
            {"Time":"x","ENERGY":{"TotalStartTime":"x","Total":1.5,"Power":60,"Voltage":230},"AM2301":{"Temperature":22.1},"TempUnit":"C"}
            """)!.AsObject());
        Assert.Equal(1.5, values["energy_total"]);
        Assert.Equal(60, values["energy_power"]);
        Assert.Equal(22.1, values["am2301_temperature"]);
        Assert.False(values.ContainsKey("energy_totalstarttime"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"mac\":\"x\"}")]
    [InlineData("garbage")]
    public void Malformed_config_is_rejected(string payload) => Assert.Null(TasmotaAdapter.ParseConfig(payload));

    [Fact]
    public void Reads_wifi_signal_and_uptime_from_state()
    {
        var j = (JsonObject)JsonNode.Parse("""{"Uptime":"1T02:03:04","POWER":"ON","Wifi":{"RSSI":72,"Signal":-64}}""")!;
        var d = TasmotaAdapter.ParseDiagnostics(j);
        Assert.Equal(-64.0, d[TasmotaAdapter.WifiSignalId]);
        Assert.Equal(86400.0 + 2 * 3600 + 3 * 60 + 4, d[TasmotaAdapter.UptimeId]);
        Assert.Equal(42.0, TasmotaAdapter.ParseDiagnostics((JsonObject)JsonNode.Parse("""{"UptimeSec":42}""")!)[TasmotaAdapter.UptimeId]);
        Assert.Empty(TasmotaAdapter.ParseDiagnostics((JsonObject)JsonNode.Parse("""{"POWER":"OFF"}""")!));
    }

    [Fact]
    public async Task Shutters_and_gaps_keep_the_relay_slot_numbering()
    {
        // Two shutter relays first, then two plain relays: those are POWER3 and POWER4 on the device.
        var d = TasmotaAdapter.ParseConfig(Dual.Replace("[1,1,0,0", "[3,3,1,1"))!;
        Assert.Equal("POWER3", d.PowerKey(3));
        var s = TasmotaAdapter.ParseState(d, JsonNode.Parse("""{"POWER1":"ON","POWER3":"ON","POWER4":"OFF"}""")!.AsObject());
        Assert.Equal(2, s.Count);
        Assert.Equal(true, s["relay3:on_off"]);
        Assert.Equal(false, s["relay4:on_off"]);

        var (adapter, mqtt, ctx) = await StartAdapter();
        await mqtt.DeliverAsync("tasmota/discovery/DC4F22778899/config", Dual.Replace("[1,1,0,0", "[3,3,1,1"));
        var desc = ctx.Discovered.Last();
        Assert.Equal(["relay3:on_off", "relay4:on_off"], desc.Capabilities.Select(c => c.Id));
        await adapter.ExecuteAsync(new DeviceCommand(desc.Id, "relay4:on_off", true), desc, CancellationToken.None);
        Assert.Equal(("cmnd/sonoff_garden/POWER4", "ON"), mqtt.Published.Last());
    }

    [Fact]
    public async Task Single_relay_in_slot_three_uses_plain_POWER()
    {
        var cfg = Dual.Replace("[1,1,0,0", "[0,0,1,0");
        var d = TasmotaAdapter.ParseConfig(cfg)!;
        Assert.Equal("POWER", d.PowerKey(3));
        var s = TasmotaAdapter.ParseState(d, JsonNode.Parse("""{"POWER":"ON"}""")!.AsObject());
        Assert.Equal(true, s["relay:on_off"]);

        var (adapter, mqtt, ctx) = await StartAdapter();
        await mqtt.DeliverAsync("tasmota/discovery/DC4F22778899/config", cfg);
        var desc = ctx.Discovered.Last();
        await adapter.ExecuteAsync(new DeviceCommand(desc.Id, "relay:on_off", false), desc, CancellationToken.None);
        Assert.Equal(("cmnd/sonoff_garden/POWER", "OFF"), mqtt.Published.Last());
    }

    [Theory]
    [InlineData("\"t\":\"sonoff_garden\"", "\"t\":\"#\"")]
    [InlineData("\"t\":\"sonoff_garden\"", "\"t\":\"a/+\"")]
    [InlineData("%prefix%/%topic%/", "%prefix%//%topic%/")]
    [InlineData("\"t\":\"sonoff_garden\"", "\"t\":\"\"")]
    public void Wildcard_or_empty_topic_levels_are_rejected(string find, string replace)
        => Assert.Null(TasmotaAdapter.ParseConfig(Dual.Replace(find, replace)));

    [Fact]
    public async Task Removing_and_re_adding_a_device_does_not_duplicate_handlers()
    {
        var (_, mqtt, ctx) = await StartAdapter();
        var baseline = mqtt.Filters.Count;
        await mqtt.DeliverAsync("tasmota/discovery/DC4F22778899/config", Dual);
        var perDevice = mqtt.Filters.Count - baseline;
        Assert.Equal(5, perDevice);
        await mqtt.DeliverAsync("tasmota/discovery/DC4F22778899/config", Dual);       // repeated announcement
        Assert.Equal(baseline + perDevice, mqtt.Filters.Count);
        await mqtt.DeliverAsync("tasmota/discovery/DC4F22778899/config", "");         // removed
        Assert.Equal(baseline, mqtt.Filters.Count);
        await mqtt.DeliverAsync("tasmota/discovery/DC4F22778899/config", Dual);       // back again
        Assert.Equal(baseline + perDevice, mqtt.Filters.Count);

        ctx.States.Clear();
        await mqtt.DeliverAsync("stat/sonoff_garden/RESULT", """{"POWER1":"ON"}""");
        Assert.Single(ctx.States);
    }

    private static async Task<(TasmotaAdapter, FakeMqtt, RecordingContext)> StartAdapter()
    {
        var mqtt = new FakeMqtt();
        var ctx = new RecordingContext();
        var adapter = new TasmotaAdapter(mqtt);
        await adapter.StartAsync(ctx, CancellationToken.None);
        return (adapter, mqtt, ctx);
    }
}
