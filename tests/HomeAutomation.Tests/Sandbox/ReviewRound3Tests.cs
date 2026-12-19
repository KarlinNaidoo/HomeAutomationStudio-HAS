extern alias sandbox;
using HomeAutomation.Adapters.Mqtt;
using HomeAutomation.Simulator;
using HomeAutomation.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using sandbox::HomeAutomation.Sandbox.World;
using Opts = Microsoft.Extensions.Options.Options;

namespace HomeAutomation.Tests.Sandbox;

/// <summary>Design rules from review round 3 (no broker).</summary>
public class ReviewRound3DesignTests
{
    private static DeviceConfig Device(string board, string kind, double volts, int ma, params PartConfig[] parts) => new()
    {
        Id = "d", Name = "Test", RoomId = "r", Mac = "AABBCCDDEEFF", Board = board,
        Firmware = Catalog.Board(board)!.Firmwares[0], Parts = [.. parts], SupplyKind = kind, SupplyVolts = volts, SupplyMa = ma,
    };

    private static PartConfig P(string id, string part, params (string Role, string Pin)[] pins) => new()
    {
        Id = id, Part = part, Name = id, Pins = pins.ToDictionary(p => p.Role, p => p.Pin),
    };

    private static PartConfig With(PartConfig p, params (string K, double V)[] opts)
    {
        foreach (var (k, v) in opts) p.Options[k] = v;
        return p;
    }

    private static PartConfig Load(string id, string drives, double watts, string? pin = null, bool contactor = false)
    {
        var p = new PartConfig { Id = id, Part = "relay", Name = id, Drives = drives, Options = new() { ["loadWatts"] = watts } };
        if (pin is not null) p.Pins["in"] = pin;
        if (contactor) p.Options["viaContactor"] = 1;
        return p;
    }

    private static IReadOnlyList<DesignIssue> Issues(DeviceConfig d) => DeviceDesign.Validate(d);

    private static DeviceConfig MeterPlug() => Device("esp32-c6", "usb", 5, 2000,
        P("meter", "hlw8012", ("sel", "GPIO18"), ("cf", "GPIO19"), ("cf1", "GPIO20")), Load("plug", "appliance", 100, "GPIO21"));

    [Fact]
    public void Every_issue_has_a_stable_code_and_category()
    {
        var designs = new[]
        {
            MeterPlug(),
            Device("esp32-c6", "usb", 5, 500, With(P("strip", "ws2812b", ("data", "GPIO18")), ("leds", 300))),
            Device("esp32-c6", "psu", 12, 2000, P("a", "reed", ("in", "GPIO9")), P("b", "dht22", ("data", "GPIO9"))),
            Device("sonoff-dual", "mains", 230, 1000, Load("r1", "heater", 2000), Load("r2", "pump", 1500)),
            Device("esp8266-d1mini", "battery", 3.7, 3000, P("s", "sht40", ("sda", "GPIO4"), ("scl", "GPIO5"))),
        };
        var all = designs.SelectMany(Issues).ToList();
        Assert.NotEmpty(all);
        Assert.All(all, i => Assert.NotEqual("info.general", i.Code));
        Assert.All(all, i => Assert.Contains(i.Category, new[] { "power", "safety", "wiring", "info" }));
        // The HLW8012 danger is a safety error, not a power or wiring one.
        var danger = Assert.Single(Issues(MeterPlug()), i => i.Code == "mains.meter-danger");
        Assert.Equal(("error", "safety"), (danger.Level, danger.Category));
    }

    [Fact]
    public void An_hlw8012_no_longer_kills_the_suggested_supply()
    {
        var s = DeviceDesign.Power(MeterPlug()).SuggestedSupply;
        Assert.NotNull(s);
        Assert.Equal(5, s!.Volts);
    }

    [Fact]
    public void Suggested_supply_uses_the_same_80_percent_derating_as_the_strip_check()
    {
        // 70 LEDs = 4.2 A + board: a 5 V 7 A supply runs it at under 80 %; never a supply the strip check then rejects.
        foreach (var leds in new[] { 40, 70, 100, 130 })
        {
            var d = Device("esp32-s3", "usb", 5, 1000, With(P("strip", "ws2812b", ("data", "GPIO16")), ("leds", leds)));
            var s = DeviceDesign.Power(d).SuggestedSupply;
            Assert.NotNull(s);
            Assert.True(s!.LoadMa <= s.Ma * Circuit.ContinuousDerating, $"{leds} LEDs: {s.LoadMa} mA on {s.Ma} mA");
            var trial = Device("esp32-s3", s.Kind, s.Volts, s.Ma, With(P("strip", "ws2812b", ("data", "GPIO16")), ("leds", leds)));
            Assert.DoesNotContain(Circuit.Plan(trial).Issues, i => i.Code == "strip.supply");
        }
    }

    [Fact]
    public void Sonoff_resistive_loads_use_the_full_rating_and_motors_keep_25_percent()
    {
        // 2000 W heater = 8.7 A on a 10 A Basic: over 80 % continuous (warning) but within the resistive rating.
        var heater = Issues(Device("sonoff-basic", "mains", 230, 1000, Load("relay", "heater", 2000)));
        Assert.DoesNotContain(heater, i => i.Level == "error");
        Assert.Contains(heater, i => i.Level == "warning" && i.Code == "mains.relay-rating");
        Assert.Contains(Issues(Device("sonoff-basic", "mains", 230, 1000, Load("relay", "heater", 2400))), i => i.Level == "error" && i.Code == "mains.relay-rating");
        Assert.Contains(Issues(Device("sonoff-basic", "mains", 230, 1000, Load("relay", "pump", 1500))), i => i.Level == "error" && i.Message.Contains("25%"));
        // A 3 kW geyser (13 A) on the 15 A POW: contactor advice (10 A or more), no error.
        var geyser = Issues(Device("sonoff-pow", "mains", 230, 1000, Load("relay", "geyser", 3000)));
        Assert.DoesNotContain(geyser, i => i.Level == "error");
        Assert.Contains(geyser, i => i.Code == "mains.contactor" && i.Level == "warning");
        // The generic SRD relay module keeps 50 % for resistive loads.
        Assert.Contains(Issues(Device("esp32-c6", "usb", 5, 2000, Load("relay", "heater", 1500, "GPIO4"))), i => i.Level == "error" && i.Message.Contains("50%"));
    }

    [Fact]
    public void Sonoff_dual_is_checked_per_gang_and_in_total()
    {
        var perGang = Issues(Device("sonoff-dual", "mains", 230, 1000, Load("r1", "heater", 2400), Load("r2", "light", 50)));
        Assert.Contains(perGang, i => i.Level == "error" && i.PartId == "r1" && i.Message.Contains("gang"));
        var total = Issues(Device("sonoff-dual", "mains", 230, 1000, Load("r1", "heater", 2000), Load("r2", "heater", 2000)));
        Assert.Contains(total, i => i.Level == "error" && i.PartId is null && i.Message.Contains("3500 W"));
        var warm = Issues(Device("sonoff-dual", "mains", 230, 1000, Load("r1", "heater", 1500), Load("r2", "heater", 1500)));
        Assert.DoesNotContain(warm, i => i.Level == "error");
        Assert.Contains(warm, i => i.Level == "warning" && i.Message.Contains("15 A total"));
    }

    [Fact]
    public void Relay_module_via_contactor_gets_a_sized_contactor_snubber_and_notes()
    {
        var plan = Circuit.Plan(Device("esp32-c6", "usb", 5, 2000, Load("geyser", "geyser", 4000, "GPIO4", contactor: true)));
        Assert.Contains(plan.Bom, b => b.Name == "2-pole modular contactor" && b.Spec.Contains("230 V AC coil") && b.Spec.Contains("AC-7a 25 A"));
        Assert.Contains(plan.Bom, b => b.Name.Contains("RC snubber"));
        Assert.Contains(plan.Issues, i => i.Level == "info" && i.Code == "mains.contactor");
        var pump = Circuit.Plan(Device("esp32-c6", "usb", 5, 2000, Load("pump", "pump", 1100, "GPIO4", contactor: true)));
        Assert.Contains(pump.Issues, i => i.Message.Contains("AC-3"));
        var small = Load("geyser", "geyser", 4000, "GPIO4", contactor: true);
        small.Options["contactorA"] = 16;
        Assert.Contains(Circuit.Plan(Device("esp32-c6", "usb", 5, 2000, small)).Issues, i => i.Level == "error" && i.Code == "mains.contactor-rating");
    }

    [Fact]
    public void A_strip_end_below_its_minimum_voltage_is_flagged()
    {
        var plan = Circuit.Plan(Device("esp32-s3", "psu", 5, 40000, With(P("strip", "ws2812b", ("data", "GPIO16")), ("leds", 300), ("feedWireM", 20))));
        var s = Assert.Single(plan.Strips);
        Assert.True(s.Workable && s.EndVolts < s.MinVolts, $"{s.EndVolts} V");
        Assert.Contains(plan.Issues, i => i.PartId == "strip" && i.Message.Contains("below the 4.5 V"));
    }

    [Fact]
    public void Boot_mode_pins_of_the_s3_and_c6_must_be_high()
    {
        Assert.Contains(Issues(Device("esp32-s3", "usb", 5, 1000, P("door", "reed", ("in", "GPIO0")))), i => i.Level == "error" && i.Code == "wiring.boot-strap");
        Assert.Contains(Issues(Device("esp32-c6", "usb", 5, 1000, P("pir", "hc-sr501", ("out", "GPIO9")))), i => i.Level == "error" && i.Code == "wiring.boot-strap");
        var c6 = Catalog.Board("esp32-c6")!;
        Assert.True(c6.Pin("GPIO4")!.Has(PinFlags.Strapping));
        Assert.True(c6.Pin("GPIO5")!.Has(PinFlags.Strapping));
    }

    [Fact]
    public void Wire_sizes_neutral_and_spec_strings_are_clean()
    {
        Assert.Equal("1.0 mm²", Circuit.Mm2(18));
        var product = Circuit.Plan(Device("sonoff-basic", "mains", 230, 1000, Load("relay", "light", 40)));
        var n = Assert.Single(product.Schematic.Blocks.Single(b => b.Ref == "U1").Pins, p => p.Name == "N");
        Assert.Equal("neutral", n.Net);
        // No brackets inside brackets in the BOM or the suggested converters.
        var d = Device("esp32-c6", "usb", 5, 2000, With(P("strip", "ws2815", ("data", "GPIO18")), ("leds", 120)));
        var texts = Circuit.Plan(Device("esp32-c6", "psu", 12, 8500, With(P("strip", "ws2815", ("data", "GPIO18")), ("leds", 120)))).Bom.Select(b => b.Spec)
            .Concat(DeviceDesign.Power(d).SuggestedSupply!.Converters);
        foreach (var t in texts)
        {
            var depth = 0;
            foreach (var ch in t)
            {
                if (ch == '(') depth++;
                if (ch == ')') depth--;
                Assert.True(depth <= 1, $"nested brackets in '{t}'");
            }
        }
    }

    [Fact]
    public void A_d1_mini_strip_over_half_an_amp_is_fed_from_the_psu()
    {
        var issues = Issues(Device("esp8266-d1mini", "usb", 5, 3000, With(P("strip", "ws2812b", ("data", "GPIO2")), ("leds", 30))));
        Assert.Contains(issues, i => i.Code == "strip.board-feed" && i.Message.Contains("not through the D1 mini"));
        Assert.DoesNotContain(Issues(Device("esp8266-d1mini", "usb", 5, 3000, With(P("strip", "ws2812b", ("data", "GPIO2")), ("leds", 5)))), i => i.Code == "strip.board-feed");
    }

    [Fact]
    public void Firmware_yaml_carries_the_room_as_area()
    {
        var yaml = DeviceDesign.FirmwareConfig(Device("esp32-c6", "usb", 5, 1000), new NetworkConfig(), "Main Bedroom");
        Assert.Contains("  area: \"Main Bedroom\"", yaml);
    }
}

public class ReviewRound3FirmwareTests
{
    [Fact]
    public async Task Tasmota_uptime_advances()
    {
        var s = new TasmotaSonoff("plug", "DC4F22000099", SonoffModel.BasicR2) { TimeSource = () => new DateTimeOffset(2026, 6, 1, 7, 30, 0, TimeSpan.FromHours(2)) };
        var first = s.Uptime;
        Assert.Matches(@"^\d+T\d\d:\d\d:\d\d$", first);
        await Task.Delay(1100);
        Assert.NotEqual(first, s.Uptime);
    }

    [Fact]
    public async Task Clearing_retained_topics_without_a_session_throws_so_callers_fall_back()
    {
        await using var node = new EsphomeNode("n", "N", "AABBCCDDEEFF", "esp32dev", []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.ClearRetainedAsync(["homeassistant/sensor/n/x/config"]));
    }

    [Fact]
    public void Discovery_suggested_area_is_parsed_and_kept_as_device_metadata()
    {
        const string cfg = """{"name":"Temp","stat_t":"n/sensor/t/state","uniq_id":"x1","dev":{"ids":"aabbccddeeff","name":"N","sa":"Kitchen"}}""";
        var e = HaDiscovery.Parse("homeassistant", "homeassistant/sensor/n/t/config", cfg)!;
        Assert.Equal("Kitchen", e.SuggestedArea);
    }
}

/// <summary>Re-flash hand-over against a real broker.</summary>
public sealed class ReviewRound3BrokerTests : IAsyncLifetime
{
    private TestBroker _broker = null!;
    private SandboxWorld _world = null!;
    private string _dir = null!;

    public async Task InitializeAsync()
    {
        _broker = await TestBroker.StartAsync();
        _dir = Path.Combine(Path.GetTempPath(), "has-sandbox-r3-" + Guid.NewGuid().ToString("N")[..8]);
        _world = new SandboxWorld(Opts.Create(new SandboxOptions { DataPath = _dir, MqttHost = "127.0.0.1", MqttPort = _broker.Port, SensorIntervalSeconds = 1 }), NullLogger<SandboxWorld>.Instance);
        await _world.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _world.DisposeAsync();
        await _broker.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task Reflash_clears_only_removed_topics_and_the_old_firmware_never_re_announces()
    {
        var hallway = _world.Devices.First(d => d.Config.Name == "Hallway Sensor");
        await Wait.UntilAsync(() => hallway.Stage == Stage.Online && hallway.Firmware?.IsConnected == true, TimeSpan.FromSeconds(30), "online");
        var oldFw = hallway.Firmware!;
        var oldTopics = oldFw.DiscoveryTopics.ToList();
        Assert.Contains(oldTopics, t => t.Contains("/front_door/", StringComparison.Ordinal));
        var since = _world.FeedHead;
        // Remove the reed switch: only its discovery topic may be cleared, the others stay so the hub keeps the device.
        Assert.Null(await _world.WithLock(() => _world.UpdateDevice(hallway.Config.Id, new DeviceDraft { Parts = [.. hallway.Config.Parts.Where(p => p.Id != "front_door")] })));
        await Wait.UntilAsync(() => hallway.Stage == Stage.Online && hallway.Firmware is { IsConnected: true } f && !ReferenceEquals(f, oldFw), TimeSpan.FromSeconds(30), "back online on the new firmware");

        var feed = _world.FeedSince(since, 4000).Where(f => f.DeviceId == hallway.Config.Id).ToList();
        var cleared = feed.Where(f => f.Packet is { Outbound: true, Retain: true, Payload: "" } pk && oldTopics.Contains(pk.Topic)).Select(f => f.Packet!.Topic).ToList();
        // (Clears of the pre-ESPHome-naming legacy topics on each connect are not discovery the old firmware published.)
        var front = Assert.Single(cleared);
        Assert.Contains("/front_door/", front);
        // Between the clean shutdown and the reboot nothing re-announces discovery (the old firmware must not reconnect).
        var offline = feed.FindIndex(f => f.Packet is { Payload: "offline" } p && p.Topic.EndsWith("/status", StringComparison.Ordinal));
        var boot = feed.FindIndex(f => f.Line?.StartsWith("ESP-ROM:", StringComparison.Ordinal) == true || f.Line?.Contains("2nd stage bootloader") == true);
        Assert.True(offline >= 0 && boot > offline, $"offline {offline}, boot {boot}");
        Assert.DoesNotContain(feed.Skip(offline).Take(boot - offline), f => f.Packet is { Outbound: true, Retain: true } p && p.Payload.Length > 0 && p.Topic.StartsWith("homeassistant/", StringComparison.Ordinal));
    }
}
