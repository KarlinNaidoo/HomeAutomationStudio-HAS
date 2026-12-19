extern alias sandbox;
using System.Text.Json;
using sandbox::HomeAutomation.Sandbox.World;

namespace HomeAutomation.Tests.Sandbox;

public class CircuitTests
{
    private static DeviceConfig Device(string board, string kind, double volts, int ma, params PartConfig[] parts) => new()
    {
        Id = "d", Name = "Test", RoomId = "r", Mac = "AABBCCDDEEFF", Board = board,
        Firmware = Catalog.Board(board)!.Firmwares[0], Parts = [.. parts], SupplyKind = kind, SupplyVolts = volts, SupplyMa = ma,
    };

    private static PartConfig Strip(string part, int leds, double dataM = 0.3, double feeds = 0) => new()
    {
        Id = "strip", Part = part, Name = "Strip", Pins = new() { ["data"] = "GPIO18" },
        Options = new() { ["leds"] = leds, ["dataWireM"] = dataM, ["feeds"] = feeds },
    };

    private static PartConfig Sht40() => new() { Id = "climate", Part = "sht40", Name = "Climate", Pins = new() { ["sda"] = "GPIO6", ["scl"] = "GPIO7" } };

    [Fact]
    public void Usb_powered_c6_needs_no_converter()
    {
        var plan = Circuit.Plan(Device("esp32-c6", "usb", 5, 1000, Sht40()));
        Assert.DoesNotContain(plan.Bom, b => b.Name.Contains("buck", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan.Issues, i => i.Level == "error");
        Assert.Contains(plan.Rails, r => r.Id == "3v3");
    }

    [Fact]
    public void Twelve_volt_supply_adds_a_buck_converter_for_the_esp()
    {
        var plan = Circuit.Plan(Device("esp32-c6", "psu", 12, 4200, Sht40()));
        var buck = Assert.Single(plan.Bom, b => b.Name.Contains("buck", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("12 V to 5 V", buck.Spec);
        Assert.Contains(plan.Rails, r => r.Id == "5v" && r.FedFrom == "src");
        Assert.Contains(plan.Schematic.Blocks, b => b.Kind == "regulator");
    }

    [Fact]
    public void Twelve_volt_strip_on_a_five_volt_supply_is_an_error()
    {
        var plan = Circuit.Plan(Device("esp32-c6", "psu", 5, 10000, Strip("ws2815", 60)));
        Assert.Contains(plan.Issues, i => i.Level == "error" && i.Message.Contains("needs 12 V"));
    }

    [Fact]
    public void Long_five_volt_strip_needs_power_injection_fuses_and_a_level_shifter()
    {
        var plan = Circuit.Plan(Device("esp32-s3", "psu", 5, 40000, Strip("ws2812b", 300)));
        var strip = Assert.Single(plan.Strips);
        Assert.Equal(5, strip.LengthM, 1);
        Assert.Equal(18, strip.PeakA, 1);
        Assert.True(strip.RecommendedFeeds >= 3, $"feeds {strip.RecommendedFeeds}");
        Assert.True(strip.EndVolts >= 4.5, $"end {strip.EndVolts}");
        Assert.Contains(plan.Bom, b => b.Name.Contains("74AHCT125"));
        Assert.Contains(plan.Bom, b => b.Name.Contains("fuse", StringComparison.OrdinalIgnoreCase) && b.Qty == strip.Feeds);
    }

    [Fact]
    public void Feeding_a_long_strip_from_one_end_sags_and_warns()
    {
        var plan = Circuit.Plan(Device("esp32-s3", "psu", 5, 40000, Strip("ws2812b", 300, feeds: 1)));
        var strip = Assert.Single(plan.Strips);
        Assert.True(strip.EndVolts < 4.5, $"end {strip.EndVolts}");
        Assert.Contains(plan.Issues, i => i.Message.Contains("Inject power"));
    }

    [Fact]
    public void Undersized_psu_suggests_a_bigger_one_or_a_brightness_cap()
    {
        var plan = Circuit.Plan(Device("esp32-s3", "psu", 5, 7000, Strip("ws2812b", 300)));
        var strip = Assert.Single(plan.Strips);
        Assert.NotNull(strip.BrightnessCapPct);
        Assert.Contains(plan.Issues, i => i.Message.Contains("Use a Mean Well"));
    }

    [Fact]
    public void Long_data_runs_get_rs485_advice()
    {
        var plan = Circuit.Plan(Device("esp32-c6", "psu", 12, 8500, Strip("ws2815", 300, dataM: 20)));
        Assert.Contains("RS-485", Assert.Single(plan.Strips).DataFix);
    }

    [Fact]
    public void Battery_build_adds_charger_ldo_and_runtime()
    {
        var plan = Circuit.Plan(Device("esp32-c6", "battery", 3.7, 3000, Sht40()));
        Assert.Contains(plan.Bom, b => b.Name.Contains("TP4056"));
        Assert.Contains(plan.Bom, b => b.Name.Contains("LDO"));
        Assert.NotNull(plan.Runtime);
    }

    [Fact]
    public void Live_load_overloads_a_small_supply_at_full_white()
    {
        var d = Device("esp32-s3", "usb", 5, 2000, Strip("ws2812b", 60));
        Assert.Null(Circuit.Live(d, new Dictionary<string, double>(), new Dictionary<string, bool>()).Overload);
        var live = Circuit.Live(d, new Dictionary<string, double> { ["strip"] = 1 }, new Dictionary<string, bool>());
        Assert.NotNull(live.Overload);
        Assert.True(live.StripEndVolts["strip"] < 5);
    }

    [Fact]
    public void Default_world_designs_have_no_circuit_errors()
    {
        var world = DefaultWorld.Create();
        foreach (var d in world.Devices)
        {
            var plan = Circuit.Plan(d);
            Assert.DoesNotContain(plan.Issues, i => i.Level == "error");
            JsonSerializer.Serialize(plan); // must serialise for the UI
        }
    }
}
