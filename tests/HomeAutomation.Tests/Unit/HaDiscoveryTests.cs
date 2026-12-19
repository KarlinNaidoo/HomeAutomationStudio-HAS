using HomeAutomation.Adapters.Mqtt;
using HomeAutomation.Core.Model;
using HomeAutomation.Tests.Infrastructure;

namespace HomeAutomation.Tests.Unit;

public class HaDiscoveryTests
{
    private const string EsphomeLight = """
        {"name":"LED Strip","schema":"json","stat_t":"led/light/strip/state","cmd_t":"led/light/strip/command",
         "avty_t":"led/status","uniq_id":"ESPlightstrip","sup_clrm":["rgb"],"brightness":true,"effect":true,
         "fx_list":["None","Rainbow"],"dev":{"ids":"a0b1c2","name":"led","sw":"esphome v2026.11.0","mdl":"esp32","mf":"espressif"}}
        """;

    [Fact]
    public void Parses_esphome_abbreviated_light_config()
    {
        var e = HaDiscovery.Parse("homeassistant", "homeassistant/light/led/strip/config", EsphomeLight)!;
        Assert.Equal("light", e.Component);
        Assert.Equal("strip", e.ObjectId);
        Assert.Equal("a0b1c2", e.DeviceKey);
        Assert.Equal("led/light/strip/state", e.StateTopic);
        Assert.Equal("led/light/strip/command", e.CommandTopic);
        Assert.True(e.JsonSchema);
        Assert.True(e.Brightness);
        Assert.True(e.Rgb);
        Assert.False(e.ColorTemp);
        Assert.Equal(["None", "Rainbow"], e.Effects);
        Assert.Single(e.Availability);
        Assert.Equal("espressif", e.Manufacturer);
        Assert.Equal("esphome v2026.11.0", e.Firmware);
    }

    [Fact]
    public void Expands_base_topic_and_availability_list()
    {
        const string cfg = """
            {"~":"zigbee2mqtt/plug","name":"Plug","stat_t":"~","cmd_t":"~/set","val_tpl":"{{ value_json.state }}",
             "avty":[{"t":"zigbee2mqtt/bridge/state","pl_avail":"online"}],"uniq_id":"0x1234_switch","dev":{"ids":["zigbee2mqtt_0x1234"]}}
            """;
        var e = HaDiscovery.Parse("homeassistant", "homeassistant/switch/0x1234/switch/config", cfg)!;
        Assert.Equal("zigbee2mqtt/plug", e.StateTopic);
        Assert.Equal("zigbee2mqtt/plug/set", e.CommandTopic);
        Assert.Equal("state", e.ValueJsonPath);
        Assert.Equal("zigbee2mqtt_0x1234", e.DeviceKey);
        Assert.Equal("zigbee2mqtt/bridge/state", e.Availability[0].Topic);
        Assert.Equal("ON", HaDiscovery.ExtractValue("""{"state":"ON","linkquality":90}""", e.ValueJsonPath));
    }

    [Fact]
    public void Reads_suggested_area_from_device_block()
    {
        const string cfg = """
            {"name":"Temp","stat_t":"k/t","uniq_id":"k_t","dev":{"ids":"k1","name":"Kitchen sensor","sa":"Kitchen"}}
            """;
        Assert.Equal("Kitchen", HaDiscovery.Parse("homeassistant", "homeassistant/sensor/k1/t/config", cfg)!.SuggestedArea);
        Assert.Null(HaDiscovery.Parse("homeassistant", "homeassistant/light/led/strip/config", EsphomeLight)!.SuggestedArea);
    }

    [Theory]
    [InlineData("homeassistant/fan/x/y/config")]          // unsupported component
    [InlineData("homeassistant/light/x/y/state")]         // not a config topic
    [InlineData("homeassistant/light/a/b/c/d/config")]    // too deep
    public void Ignores_unsupported_topics(string topic)
        => Assert.Null(HaDiscovery.Parse("homeassistant", topic, EsphomeLight));

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("")]
    public void Malformed_payload_returns_null_instead_of_throwing(string payload)
        => Assert.Null(HaDiscovery.Parse("homeassistant", "homeassistant/light/x/y/config", payload));

    [Fact]
    public void Parses_json_light_state_into_capabilities()
    {
        var e = HaDiscovery.Parse("homeassistant", "homeassistant/light/led/strip/config", EsphomeLight)!;
        var s = MqttDiscoveryAdapter.ParseState(e, """{"state":"ON","brightness":128,"color_mode":"rgb","color":{"r":255,"g":10,"b":0},"effect":"Rainbow"}""");
        Assert.Equal(true, s["strip:on_off"]);
        Assert.Equal(50.2, s["strip:brightness"]);
        Assert.Equal(new RgbColor(255, 10, 0), s["strip:color_rgb"]);
        Assert.Equal("Rainbow", s["strip:effect"]);
    }

    [Fact]
    public void Sensor_state_ignores_non_numeric_values()
    {
        var e = HaDiscovery.Parse("homeassistant", "homeassistant/sensor/n/t/config", """{"stat_t":"n/t","unit_of_meas":"°C"}""")!;
        Assert.Equal(22.5, MqttDiscoveryAdapter.ParseState(e, "22.5")["t:measurement"]);
        Assert.Empty(MqttDiscoveryAdapter.ParseState(e, "nan"));
        Assert.Empty(MqttDiscoveryAdapter.ParseState(e, "unavailable"));
    }

    [Theory]
    [InlineData("\"stat_t\":\"led/sw/state\"", true)]
    [InlineData("\"stat_t\":\"#\"", false)]
    [InlineData("\"stat_t\":\"led/+/state\"", false)]
    [InlineData("\"cmd_t\":\"led//command\"", false)]
    [InlineData("\"avty\":[{\"t\":\"led/#\"}]", false)]
    public void Wildcard_topics_in_discovery_are_rejected(string field, bool accepted)
    {
        var cfg = $$$"""{"name":"Sw","uniq_id":"sw1",{{{field}}},"dev":{"ids":"d1"}}""";
        Assert.Equal(accepted, HaDiscovery.Parse("homeassistant", "homeassistant/switch/d1/sw/config", cfg) is not null);
    }

    [Fact]
    public async Task Device_without_availability_goes_offline_when_silent_and_back_on_next_message()
    {
        var time = new ManualTime(DateTimeOffset.Parse("2026-12-19T10:00:00Z"));
        var mqtt = new FakeMqtt();
        var ctx = new RecordingContext();
        var adapter = new MqttDiscoveryAdapter(mqtt, staleAfter: TimeSpan.FromMinutes(10), time: time);
        await adapter.StartAsync(ctx, CancellationToken.None);
        await mqtt.DeliverAsync("homeassistant/sensor/n1/temp/config",
            """{"name":"T","uniq_id":"n1t","stat_t":"n1/temp","dev":{"ids":"n1"}}""");
        await mqtt.DeliverAsync("homeassistant/sensor/n2/temp/config",
            """{"name":"T","uniq_id":"n2t","stat_t":"n2/temp","avty_t":"n2/status","dev":{"ids":"n2"}}""");
        await mqtt.DeliverAsync("n1/temp", "21.5");

        time.Advance(TimeSpan.FromMinutes(9));
        await adapter.CheckStaleAsync();
        Assert.Empty(ctx.Availability);

        time.Advance(TimeSpan.FromMinutes(2));
        await adapter.CheckStaleAsync();
        await adapter.CheckStaleAsync();      // reported once, not on every check
        Assert.Equal([("mqtt:n1", false)], ctx.Availability);   // n2 has an availability topic: left alone

        await mqtt.DeliverAsync("n1/temp", "21.7");
        Assert.Equal(("mqtt:n1", true), ctx.Availability.Last());
        await adapter.DisposeAsync();
    }
}
