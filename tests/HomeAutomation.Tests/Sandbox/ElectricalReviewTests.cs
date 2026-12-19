extern alias sandbox;
using sandbox::HomeAutomation.Sandbox.World;

namespace HomeAutomation.Tests.Sandbox;

/// <summary>Electrical and ESPHome-YAML rules from the hardware review.</summary>
public class ElectricalReviewTests
{
    private static DeviceConfig Device(string board, string kind, double volts, int ma, params PartConfig[] parts) => new()
    {
        Id = "d", Name = "Test", RoomId = "r", Mac = "AABBCCDDEEFF", Board = board,
        Firmware = Catalog.Board(board)!.Firmwares[0], Parts = [.. parts], SupplyKind = kind, SupplyVolts = volts, SupplyMa = ma,
    };

    private static PartConfig P(string id, string part, string role, string pin, params (string K, double V)[] opts) => new()
    {
        Id = id, Part = part, Name = id, Pins = new() { [role] = pin }, Options = opts.ToDictionary(o => o.K, o => o.V),
    };

    private static PartConfig Relay(string pin, double watts, string drives) => new()
    {
        Id = "relay", Part = "relay", Name = "Relay", Drives = drives, Pins = new() { ["in"] = pin }, Options = new() { ["loadWatts"] = watts },
    };

    private static IReadOnlyList<DesignIssue> Issues(DeviceConfig d) => DeviceDesign.Validate(d);

    [Fact]
    public void Relay_contacts_are_derated_by_load_type_and_mains_gets_a_safety_warning()
    {
        // 2 kW heater = 8.7 A, over 50 % of a 10 A relay.
        var heater = Issues(Device("esp32-c6", "usb", 5, 2000, Relay("GPIO4", 2000, "heater")));
        Assert.Contains(heater, i => i.Level == "error" && i.Message.Contains("contactor"));
        Assert.Contains(heater, i => i.Level == "warning" && i.Message.Contains("Certificate of Compliance"));
        Assert.Contains(heater, i => i.Message.Contains("3.3 V GPIO"));
        // 800 W pump = 3.5 A, over 25 % for a motor.
        Assert.Contains(Issues(Device("esp32-c6", "usb", 5, 2000, Relay("GPIO4", 800, "pump"))), i => i.Level == "error" && i.Message.Contains("25%"));
        // 100 W of lights is fine.
        Assert.DoesNotContain(Issues(Device("esp32-c6", "usb", 5, 2000, Relay("GPIO4", 100, "light"))), i => i.Level == "error");
    }

    [Fact]
    public void Sonoff_pow_is_15_a_and_warns_about_a_geyser()
    {
        Assert.Contains("15 A", Catalog.Board("sonoff-pow")!.Summary);
        var geyser = new DeviceConfig { Id = "g", Name = "Geyser", RoomId = "r", Mac = "DC4F22000001", Board = "sonoff-pow", Firmware = "tasmota", Parts = DefaultWorld.ProductParts("sonoff-pow"), SupplyKind = "mains", SupplyVolts = 230 };
        // The default POW geyser switches a contactor: no contact overload.
        Assert.DoesNotContain(Issues(geyser), i => i.Level == "error");
        geyser.Parts[0].Options.Remove("viaContactor");
        var issues = Issues(geyser);
        // 3 kW = 13 A resistive: within the POW's 15 A (resistive) rating but over 80 % continuous, and a contactor (in the DB) is advised.
        Assert.DoesNotContain(issues, i => i.Level == "error");
        Assert.Contains(issues, i => i.Level == "warning" && i.Message.Contains("80%"));
        Assert.Contains(issues, i => i.Level == "warning" && i.Code == "mains.contactor" && i.Message.Contains("contactor") && i.Message.Contains("DB"));
        Assert.Contains(issues, i => i.Message.Contains("POW Elite") && i.Message.Contains("double-pole isolator"));
        geyser.Parts[0].Options["loadWatts"] = 4000;
        Assert.Contains(Issues(geyser), i => i.Level == "error" && i.Message.Contains("3500 W"));
    }

    [Fact]
    public void Feed_wire_is_sized_for_the_fuse_and_feeds_sit_at_section_centres()
    {
        var plan = Circuit.Plan(Device("esp32-s3", "psu", 5, 40000, P("strip", "ws2812b", "data", "GPIO16", ("leds", 300), ("feeds", 2), ("feedWireM", 1))));
        var s = Assert.Single(plan.Strips);
        Assert.Equal([1.25, 3.75], s.FeedAtM);
        Assert.Equal(0.14, s.OhmPerM);
        // 9 A per feed -> 15 A fuse -> wire must carry 15 A: 12 AWG (14 AWG is 12 A).
        Assert.Equal("15 A", s.Fuse);
        Assert.Equal("12 AWG", s.FeedWire);
    }

    [Fact]
    public void Psu_is_sized_to_80_percent_and_the_cap_advice_is_real_esphome()
    {
        // 150 x 60 mA = 9 A + the board on a 10 A PSU: over 80 %.
        var plan = Circuit.Plan(Device("esp32-s3", "psu", 5, 10000, P("strip", "ws2812b", "data", "GPIO16", ("leds", 150))));
        var warn = Assert.Single(plan.Issues, i => i.Message.Contains("cap brightness"));
        Assert.DoesNotContain("max_power", warn.Message);
        Assert.Contains("color_correct", warn.Message);
        Assert.True(Assert.Single(plan.Strips).BrightnessCapPct < 90);
    }

    [Fact]
    public void Twelve_volt_strip_check_counts_the_esp_buck_and_bucks_are_sized_honestly()
    {
        // 336 x 25 mA = 8.4 A on an 8.5 A PSU: with the ESP's buck it is over 80 %.
        var plan = Circuit.Plan(Device("esp32-c6", "psu", 12, 8500, P("strip", "ws2815", "data", "GPIO18", ("leds", 336))));
        Assert.Contains(plan.Issues, i => i.Message.Contains("cap brightness"));
        Assert.Contains(plan.Bom, b => b.Name.StartsWith("MP1584", StringComparison.Ordinal) && b.Spec.Contains("1.5 A"));

        // A 5 V strip on 12 V: 9 A needs several XL4016s, never one undersized module or a DDR-120B (18-36 V in).
        var big = Circuit.Plan(Device("esp32-s3", "psu", 12, 12500, P("strip", "ws2812b", "data", "GPIO16", ("leds", 150))));
        var buck = Assert.Single(big.Bom, b => b.Category == "power" && b.Added && b.Spec.Contains("to 5 V"));
        Assert.DoesNotContain("DDR-120B", buck.Name);
        Assert.True(buck.Qty > 1 || buck.Name.Contains("DDR-60G"), $"{buck.Qty} x {buck.Name}");

        // 24 V to a 7.5 A WS2815 strip: the 18-36 V DDR-120B-12 is right here.
        var din = Circuit.Plan(Device("esp32-c6", "psu", 24, 14600, P("strip", "ws2815", "data", "GPIO18", ("leds", 300))));
        Assert.Contains(din.Bom, b => b.Spec.Contains("to 12 V") && b.Name.Contains("DDR-120B-12"));
    }

    [Fact]
    public void Battery_supply_compares_against_its_protection_limit_and_missing_rails_have_no_source()
    {
        var plan = Circuit.Plan(Device("esp32-c6", "battery", 3.7, 3000, P("climate", "sht40", "sda", "GPIO6")));
        var src = plan.Rails.First(r => r.Id == "src");
        Assert.Equal(Circuit.BatteryMaxA, src.CapacityA);
        Assert.Contains("h (", plan.Runtime);

        var missing = Circuit.Plan(Device("esp32-c6", "psu", 5, 10000, P("strip", "ws2815", "data", "GPIO18", ("leds", 60))));
        var rail = Assert.Single(missing.Rails, r => r.Label.Contains("missing"));
        Assert.Equal("", rail.SourceRef);
    }

    [Fact]
    public void Esp8266_boot_pins_and_pull_ups()
    {
        Assert.Contains(Issues(Device("esp8266-d1mini", "usb", 5, 1000, P("door", "reed", "in", "GPIO15"))), i => i.Level == "error" && i.Message.Contains("GPIO15"));
        Assert.Contains(Issues(Device("esp8266-d1mini", "usb", 5, 1000, Relay("GPIO15", 40, "light"))), i => i.Level == "error" && i.Message.Contains("GPIO15"));

        var d16 = Device("esp8266-d1mini", "usb", 5, 1000, P("door", "reed", "in", "GPIO16"));
        Assert.Contains(Issues(d16), i => i.Message.Contains("no internal pull-up"));
        Assert.Contains(Circuit.Plan(d16).Bom, b => b.Spec.Contains("10 k pull-up") && b.Why.Contains("GPIO16"));
        var yaml = DeviceDesign.FirmwareConfig(d16, new NetworkConfig());
        Assert.Contains("mode: INPUT   # no internal pull-up", yaml);
        Assert.DoesNotContain("INPUT_PULLUP", yaml);

        Assert.Contains(Issues(Device("esp32-devkit", "usb", 5, 1000, Relay("GPIO14", 40, "light"))), i => i.Message.Contains("clicks on briefly"));
        Assert.Null(Catalog.Board("esp32-devkit")!.Pin("GPIO37"));
    }

    [Fact]
    public void Esphome_yaml_for_strips_one_wire_adc_and_names()
    {
        var c6 = Device("esp32-c6", "psu", 12, 8500, P("strip", "ws2815", "data", "GPIO18", ("leds", 300)));
        c6.Name = "Kitchen \"Cabinet\"";
        var yaml = DeviceDesign.FirmwareConfig(c6, new NetworkConfig());
        Assert.Contains("platform: esp32_rmt_led_strip\n    chipset: WS2812\n    rgb_order: GRB", yaml);
        Assert.Contains("friendly_name: \"Kitchen \\\"Cabinet\\\"\"", yaml);

        var d1 = Device("esp8266-d1mini", "usb", 5, 2000, P("strip", "ws2812b", "data", "GPIO2"), P("soil", "soil", "aout", "A0"));
        var y1 = DeviceDesign.FirmwareConfig(d1, new NetworkConfig());
        Assert.Contains("type: esp8266_uart", y1);
        Assert.DoesNotContain("attenuation", y1);
        // Other pins work with bit-bang (flickers with Wi-Fi busy): a warning, not an error.
        var bitBang = Device("esp8266-d1mini", "usb", 5, 2000, P("strip", "ws2812b", "data", "GPIO4"));
        Assert.Contains(Issues(bitBang), i => i.Level == "warning" && i.Message.Contains("GPIO2") && i.Message.Contains("bit-bang"));
        Assert.DoesNotContain(Issues(bitBang), i => i.Level == "error");
        Assert.Contains("type: bit_bang", DeviceDesign.FirmwareConfig(bitBang, new NetworkConfig()));

        var ow = Device("esp8266-d1mini", "usb", 5, 1000, P("a", "ds18b20", "data", "GPIO4"), P("b", "ds18b20", "data", "GPIO4"));
        var y2 = DeviceDesign.FirmwareConfig(ow, new NetworkConfig());
        Assert.DoesNotContain("0x0000000000000000", y2);
        var addrA = DeviceDesign.OneWireHex(DeviceDesign.OneWireAddress(ow, ow.Parts[0]));
        var addrB = DeviceDesign.OneWireHex(DeviceDesign.OneWireAddress(ow, ow.Parts[1]));
        Assert.NotEqual(addrA, addrB);
        Assert.EndsWith("28", addrA); // family code 0x28 in the low byte, as ESPHome prints it
        Assert.Contains($"address: {addrA}", y2);
        Assert.Contains($"address: {addrB}", y2);

        // Names in the YAML are the entity names, so ESPHome derives the object ids the simulator used.
        var named = Device("esp32-c6", "usb", 5, 1000, P("light_level", "bh1750", "sda", "GPIO6"));
        named.Parts[0].Pins["scl"] = "GPIO7";
        named.Parts[0].Name = "Lounge";
        Assert.Contains("name: \"Lounge\"", DeviceDesign.FirmwareConfig(named, new NetworkConfig()));
        Assert.Equal("lounge", Assert.Single(DeviceDesign.Entities(named)).ObjectId);
    }

    [Fact]
    public void Duplicate_entity_names_are_an_error_but_the_simulator_still_gets_unique_ids()
    {
        var d = Device("esp32-c6", "usb", 5, 1000, P("a", "reed", "in", "GPIO4"), P("b", "reed", "in", "GPIO5"));
        d.Parts[0].Name = d.Parts[1].Name = "Door";
        Assert.Contains(Issues(d), i => i.Level == "error" && i.Message.Contains("object id 'door'"));
        Assert.Equal(["door", "door_2"], DeviceDesign.Entities(d).Select(e => e.ObjectId));
    }
}
