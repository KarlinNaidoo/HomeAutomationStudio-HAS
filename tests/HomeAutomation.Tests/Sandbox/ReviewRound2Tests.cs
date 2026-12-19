extern alias sandbox;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeAutomation.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using HomeAutomation.Simulator;
using MQTTnet;
using sandbox::HomeAutomation.Sandbox.World;
using Opts = Microsoft.Extensions.Options.Options;
using StaticCache = sandbox::StaticCache;

namespace HomeAutomation.Tests.Sandbox;

/// <summary>Electrical and design rules from review round 2 (no broker).</summary>
public class ReviewRound2DesignTests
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

    private static IReadOnlyList<DesignIssue> Issues(DeviceConfig d) => DeviceDesign.Validate(d);

    [Fact]
    public void Power_is_reported_per_rail_and_a_12_v_strip_is_not_counted_against_5_v()
    {
        var d = Device("esp32-c6", "psu", 12, 8500, With(P("strip", "ws2815", ("data", "GPIO18")), ("leds", 200)));
        var power = DeviceDesign.Power(d);
        Assert.Equal(12, power.SupplyVolts);
        var r12 = Assert.Single(power.Rails, r => r.Id == "12v" || (r.Id == "src" && r.Volts == 12) && r.PeakMa > 0);
        Assert.True(r12.PeakMa >= 5000, $"12 V peak {r12.PeakMa}");
        var r5 = Assert.Single(power.Rails, r => r.Id == "5v");
        Assert.True(r5.PeakMa < 1000, $"5 V peak {r5.PeakMa}");
        // From the 12 V supply: 5 A for the strip + the board through its buck, not 5 A + 0.2 A counted as if both were at 5 V.
        Assert.InRange(power.PeakMa, 5000, 5300);
    }

    [Fact]
    public void Suggested_supply_is_a_12_v_psu_with_a_buck_when_a_12_v_strip_is_on_usb()
    {
        var d = Device("esp32-c6", "usb", 5, 2000, With(P("strip", "ws2815", ("data", "GPIO18")), ("leds", 120)));
        var s = DeviceDesign.Power(d).SuggestedSupply;
        Assert.NotNull(s);
        Assert.Equal(12, s!.Volts);
        Assert.True(s.Ma >= s.LoadMa * 1.2, $"{s.Ma} mA for {s.LoadMa} mA");
        Assert.True(s.HeadroomPct >= 20);
        Assert.Contains(s.Converters, c => c.Contains("buck", StringComparison.OrdinalIgnoreCase));
        Assert.False(s.IsCurrent);

        // A design that already fits says so.
        var fine = DeviceDesign.Power(Device("esp32-c6", "usb", 5, 1000, P("climate", "sht40", ("sda", "GPIO6"), ("scl", "GPIO7")))).SuggestedSupply;
        Assert.NotNull(fine);
        Assert.Equal(5, fine!.Volts);
    }

    [Fact]
    public void Extreme_strip_options_give_a_physical_plan()
    {
        var d = Device("esp32-s3", "psu", 5, 40000, With(P("strip", "ws2812b", ("data", "GPIO16")),
            ("leds", 2000), ("perMeter", 1), ("ohmPerM", 2), ("feeds", 1), ("feedWireM", 50)));
        var s = Assert.Single(Circuit.Plan(d).Strips);
        Assert.True(s.EndVolts >= 0);
        Assert.False(s.Workable);
        Assert.All(s.FeedAtM, x => Assert.InRange(x, 0, s.LengthM));
        Assert.Contains(Issues(d), i => i.Level == "error" && i.Message.Contains("not workable"));

        var tiny = Device("esp32-s3", "psu", 5, 10000, With(P("strip", "ws2812b", ("data", "GPIO16")), ("leds", 1), ("feeds", 64)));
        var t = Assert.Single(Circuit.Plan(tiny).Strips);
        Assert.Equal(1, t.Feeds);
        Assert.All(t.FeedAtM, x => Assert.InRange(x, 0, t.LengthM));
    }

    [Fact]
    public void Yaml_has_api_and_ota_and_esp8266_ws2815_uses_the_ws2813_variant()
    {
        var yaml = DeviceDesign.FirmwareConfig(Device("esp32-c6", "usb", 5, 1000, P("climate", "sht40", ("sda", "GPIO6"), ("scl", "GPIO7"))), new NetworkConfig());
        Assert.Contains("api:\n  encryption:\n    key: !secret api_encryption_key", yaml);
        Assert.Contains("ota:\n  - platform: esphome", yaml);

        var d1 = Device("esp8266-d1mini", "psu", 12, 4200, P("strip", "ws2815", ("data", "GPIO3")));
        Assert.Contains("variant: WS2813", DeviceDesign.FirmwareConfig(d1, new NetworkConfig()));
        Assert.Contains(Issues(d1), i => i.Message.Contains("BI") && i.Message.Contains("GND"));
    }

    [Fact]
    public void Designators_are_sequential_with_one_pull_up_per_bus_and_one_level_shifter()
    {
        var d = Device("esp32-c6", "psu", 12, 8500,
            P("pipe", "ds18b20", ("data", "GPIO4")), P("air", "ds18b20", ("data", "GPIO4")),
            P("strip_a", "ws2815", ("data", "GPIO18")), P("strip_b", "ws2815", ("data", "GPIO19")),
            P("relay", "relay", ("in", "GPIO20")), P("door", "reed", ("in", "GPIO21")));
        var plan = Circuit.Plan(d);
        foreach (var group in plan.Bom.GroupBy(b => new string(b.Ref.TakeWhile(char.IsLetter).ToArray())))
        {
            var numbers = group.Select(b => int.Parse(b.Ref[group.Key.Length..])).Order().ToList();
            Assert.Equal(Enumerable.Range(1, numbers.Count), numbers);
        }
        Assert.DoesNotContain(plan.Bom, b => b.Ref == "PIPE" || b.Ref == "STRIP_A");
        Assert.Contains(plan.Bom, b => b.Ref.StartsWith('K') && b.Name.Contains("relay", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Bom, b => b.Ref.StartsWith("SW", StringComparison.Ordinal) && b.Spec == "door");
        Assert.Single(plan.Bom, b => b.Name.Contains("74AHCT125"));
        // The relay needs a driver from 3.3 V GPIO: transistor and flyback diode are in the BOM (as an option).
        Assert.Contains(plan.Bom, b => b.Ref.StartsWith('Q') && b.Name.Contains("transistor"));
        Assert.Contains(plan.Bom, b => b.Ref.StartsWith('D') && b.Spec.Contains("1N4148"));

        var oneWireLinks = plan.Schematic.Links.Where(l => l.FromPin == "GPIO4").ToList();
        Assert.Equal(2, oneWireLinks.Count);
        Assert.Single(oneWireLinks.SelectMany(l => l.Inline), i => i.Kind == "pullup");
        var shifter = Assert.Single(plan.Schematic.Blocks, b => b.Title == "74AHCT125");
        Assert.All(plan.Schematic.Links.Where(l => l.ToPin == "DATA" && l.FromPin is "GPIO18" or "GPIO19"),
            l => Assert.Contains(l.Inline, i => i.Kind == "ic" && i.Label.StartsWith(shifter.Ref, StringComparison.Ordinal)));
        // Blocks name their part so the UI can match strips without guessing from the designator.
        Assert.Contains(plan.Schematic.Blocks, b => b.PartId == "strip_a" && b.Ref.StartsWith("LED", StringComparison.Ordinal));
        // JD-VCC wiring: opto from 3.3 V, coil from 5 V.
        var relay = Assert.Single(plan.Schematic.Blocks, b => b.PartId == "relay");
        Assert.Contains(relay.Pins, p => p.Name == "VCC (opto)" && p.Net == "3v3");
        Assert.Contains(relay.Pins, p => p.Name.StartsWith("JD-VCC", StringComparison.Ordinal));
    }

    [Fact]
    public void Hlw8012_is_flagged_as_mains_potential_with_a_cf_divider_and_no_vin_advice()
    {
        var d = Device("esp32-c6", "mains", 230, 600, P("relay", "relay", ("in", "GPIO4")), P("meter", "hlw8012", ("sel", "GPIO5"), ("cf", "GPIO6"), ("cf1", "GPIO7")));
        var issues = Issues(d);
        Assert.Contains(issues, i => i.Level == "error" && i.Message.Contains("MAINS POTENTIAL") && i.Message.Contains("USB"));
        Assert.DoesNotContain(issues, i => i.PartId == "meter" && i.Message.Contains("5V/VIN"));
        Assert.DoesNotContain(issues, i => i.Message.Contains("isolated from mains"));
        // One combined mains warning (relay + HLK-PM01), not two.
        Assert.Single(issues, i => i.Message.StartsWith("Mains (230 V AC)", StringComparison.Ordinal));
        Assert.Contains("HLK-PM01", issues.Single(i => i.Message.StartsWith("Mains (230 V AC)", StringComparison.Ordinal)).Message);
        var plan = Circuit.Plan(d);
        Assert.Contains(plan.Bom, b => b.Spec.StartsWith("10 k") && b.Why.Contains("CF"));
        Assert.Contains(plan.Bom, b => b.Spec.StartsWith("20 k") && b.Why.Contains("CF"));
        Assert.Contains(plan.Schematic.Links.Where(l => l.ToPin is "CF" or "CF1").SelectMany(l => l.Inline), i => i.Kind == "divider");
    }

    [Fact]
    public void Boot_strapping_pins_are_checked_per_part()
    {
        // ESP8266 GPIO15 must be low at reset.
        Assert.Contains(Issues(Device("esp8266-d1mini", "usb", 5, 1000, P("c", "bme280", ("sda", "GPIO15"), ("scl", "GPIO5")))), i => i.Level == "error" && i.Message.Contains("GPIO15"));
        Assert.Contains(Issues(Device("esp8266-d1mini", "usb", 5, 1000, P("r", "ld2410", ("tx", "GPIO1"), ("rx", "GPIO15")))), i => i.Level == "error" && i.Message.Contains("GPIO15"));
        var pir15 = Issues(Device("esp8266-d1mini", "usb", 5, 1000, P("m", "am312", ("out", "GPIO15"))));
        Assert.Contains(pir15, i => i.Level == "warning" && i.Message.Contains("GPIO15"));
        Assert.DoesNotContain(pir15, i => i.Level == "error");
        // GPIO0/GPIO2 (ESP8266) and GPIO0 (classic ESP32) must be high at reset.
        Assert.Contains(Issues(Device("esp32-devkit", "usb", 5, 1000, P("door", "reed", ("in", "GPIO0")))), i => i.Level == "error" && i.Message.Contains("GPIO0"));
        Assert.Contains(Issues(Device("esp8266-d1mini", "usb", 5, 1000, P("m", "hc-sr501", ("out", "GPIO2")))), i => i.Level == "error" && i.Message.Contains("GPIO2"));
        var button = Issues(Device("esp32-devkit", "usb", 5, 1000, P("b", "button", ("in", "GPIO0"))));
        Assert.Contains(button, i => i.Level == "warning" && i.Message.Contains("flash mode"));
        Assert.DoesNotContain(button, i => i.Level == "error");
        // Logger advice only for UART0 TX; RX gets the USB-serial note.
        Assert.Contains(Issues(Device("esp8266-d1mini", "usb", 5, 1000, P("b", "button", ("in", "GPIO1")))), i => i.Message.Contains("baud_rate: 0"));
        var rx = Issues(Device("esp8266-d1mini", "usb", 5, 1000, P("b", "button", ("in", "GPIO3"))));
        Assert.DoesNotContain(rx, i => i.Message.Contains("baud_rate: 0"));
        Assert.Contains(rx, i => i.Message.Contains("USB-serial"));
        // LD2410 on a D1 mini: recommend hardware UART0.
        Assert.Contains(Issues(Device("esp8266-d1mini", "usb", 5, 1000, P("r", "ld2410", ("tx", "GPIO12"), ("rx", "GPIO14")))), i => i.Message.Contains("GPIO15 / RX GPIO13"));
    }

    [Fact]
    public void Sonoff_relays_are_derated_by_load_type()
    {
        var pump = Device("sonoff-basic", "mains", 230, 1000, new PartConfig { Id = "relay", Part = "relay", Name = "Pump", Drives = "pump", Options = new() { ["loadWatts"] = 1500 } });
        Assert.Contains(Issues(pump), i => i.Level == "error" && i.Message.Contains("25%"));
        var lamp = Device("sonoff-basic", "mains", 230, 1000, new PartConfig { Id = "relay", Part = "relay", Name = "Lamp", Drives = "light", Options = new() { ["loadWatts"] = 100 } });
        Assert.DoesNotContain(Issues(lamp), i => i.Level == "error");
    }

    [Fact]
    public void Converters_use_corrected_ratings_and_the_mp1584_stays_below_20_v()
    {
        // 24 V in: no MP1584 any more (28 V absolute maximum), and no contradictory warning.
        var plan = Circuit.Plan(Device("esp32-c6", "psu", 24, 4500, P("climate", "sht40", ("sda", "GPIO6"), ("scl", "GPIO7"))));
        Assert.DoesNotContain(plan.Bom, b => b.Name.StartsWith("MP1584", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Issues, i => i.Message.Contains("MP1584"));
        // 12 V in, 7 A at 5 V: the DDR-60G-5 now delivers 10.8 A.
        var ddr = Circuit.Plan(Device("esp32-s3", "psu", 12, 12500, With(P("strip", "ws2812b", ("data", "GPIO16")), ("leds", 110))));
        Assert.Contains(ddr.Bom, b => b.Name.Contains("DDR-60G-5") && b.Spec.Contains("10.8 A"));
        // No duplicate "never feed into VIN" when the 5 V rail already has a 'no converter fits' error.
        var huge = Circuit.Plan(Device("esp32-s3", "psu", 24, 14600, With(P("strip", "ws2812b", ("data", "GPIO16")), ("leds", 600))));
        Assert.Contains(huge.Issues, i => i.Level == "error" && i.Message.StartsWith("No step-down converter", StringComparison.Ordinal));
        Assert.DoesNotContain(huge.Issues, i => i.Message.StartsWith("Never feed", StringComparison.Ordinal));
    }

    [Fact]
    public void Wires_show_mm2_and_fuses_use_standard_parts()
    {
        var plan = Circuit.Plan(Device("esp32-s3", "psu", 5, 40000, With(P("strip", "ws2812b", ("data", "GPIO16")), ("leds", 300), ("feeds", 2))));
        Assert.Contains(plan.Bom, b => b.Name.StartsWith("Silicone feed wire", StringComparison.Ordinal) && b.Spec.Contains("mm²"));
        // 3 LEDs = 0.18 A: a 0.5 A fuse is a 5x20 mm glass fuse, not a blade.
        var small = Circuit.Plan(Device("esp32-s3", "psu", 5, 10000, With(P("strip", "ws2812b", ("data", "GPIO16")), ("leds", 3))));
        Assert.Contains(small.Bom, b => b.Category == "protection" && b.Name.Contains("5x20") && b.Spec == "0.5 A");
    }

    [Fact]
    public void One_wire_addresses_are_stable_valid_and_have_the_ds18b20_family_code()
    {
        var d = Device("esp32-c6", "usb", 5, 1000, P("a", "ds18b20", ("data", "GPIO4")));
        var a = DeviceDesign.OneWireAddress(d, d.Parts[0]);
        Assert.Equal(a, DeviceDesign.OneWireAddress(d, d.Parts[0]));
        Assert.Equal(0x28UL, a & 0xFF);
        Assert.NotEqual(a, DeviceDesign.OneWireAddress(WithMac("112233445566"), d.Parts[0]));
    }

    private static DeviceConfig WithMac(string mac) => new() { Id = "d", Name = "T", RoomId = "r", Mac = mac, Board = "esp32-c6", Firmware = "esphome" };

    [Fact]
    public void Index_html_is_never_cached_but_hashed_assets_are_immutable()
    {
        static string? Header(string path, string file)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = path;
            StaticCache.Apply(ctx, file);
            return ctx.Response.Headers.CacheControl;
        }
        Assert.Equal("no-cache", Header("/index.html", "index.html"));
        Assert.Equal("no-cache", Header("/devices/x", "index.html"));
        Assert.Equal("no-cache", Header("/assets/missing.js", "index.html"));
        Assert.Contains("immutable", Header("/assets/index-abc123.js", "index-abc123.js"));
    }
}

/// <summary>World loading, persistence and device life cycle from review round 2 (no broker).</summary>
public sealed class ReviewRound2WorldTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "has-sandbox-r2-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<SandboxWorld> _worlds = [];

    private SandboxWorld NewWorld()
    {
        var w = new SandboxWorld(Opts.Create(new SandboxOptions { DataPath = _dir, MqttHost = "127.0.0.1", MqttPort = 1 }), NullLogger<SandboxWorld>.Instance);
        _worlds.Add(w);
        return w;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var w in _worlds) await w.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private async Task WriteWorld(JsonNode node)
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "world.json"), node.ToJsonString());
    }

    [Fact]
    public async Task Damaged_devices_are_repaired_on_load_instead_of_crashing_the_host()
    {
        var node = JsonSerializer.SerializeToNode(DefaultWorld.Create(), SandboxWorld.JsonOptions)!;
        var devices = node["devices"]!.AsArray();
        devices[0]!["mac"] = null;                                   // null MAC used to crash-loop the host
        devices[1]!["name"] = "";                                    // empty name broke /api/world
        devices[2]!["mac"] = devices[3]!["mac"]!.GetValue<string>(); // duplicate MAC
        var parts = devices[3]!["parts"]!.AsArray();
        parts[0]!["id"] = "Not An Id!";
        parts[0]!["name"] = null;
        node["leases"] = new JsonObject { ["FFFFFFFFFFFF"] = "192.168.1.150", [devices[3]!["mac"]!.GetValue<string>()] = "192.168.1.120", [devices[4]!["mac"]!.GetValue<string>()] = "192.168.1.120" };
        node.AsObject().Remove("version"); // missing version reads as 1
        await WriteWorld(node);

        var w = NewWorld();
        Assert.False(w.SavingDisabled);
        Assert.Equal(devices.Count, w.Config.Devices.Count);
        Assert.All(w.Config.Devices, d => Assert.Matches("^[0-9A-Fa-f]{12}$", d.Mac));
        Assert.Equal(w.Config.Devices.Count, w.Config.Devices.Select(d => d.Mac.ToUpperInvariant()).Distinct().Count());
        Assert.All(w.Config.Devices, d => Assert.False(string.IsNullOrWhiteSpace(d.Name)));
        Assert.All(w.Config.Devices.SelectMany(d => d.Parts), p => { Assert.Matches("^[a-z][a-z0-9_]{0,39}$", p.Id); Assert.False(string.IsNullOrWhiteSpace(p.Name)); });
        Assert.False(w.Leases.ContainsKey("FFFFFFFFFFFF"));
        Assert.Single(w.Leases.Values, ip => ip == "192.168.1.120");

        await w.StartAsync(CancellationToken.None);
        var snapshot = await w.ReadAsync(() => JsonSerializer.Serialize(sandbox::HomeAutomation.Sandbox.Snapshot.World(w, null)));
        Assert.NotEmpty(snapshot);
        await w.StopAsync(CancellationToken.None);
        Assert.Contains($"\"version\": {WorldConfig.CurrentVersion}", await File.ReadAllTextAsync(Path.Combine(_dir, "world.json")));
    }

    [Fact]
    public async Task Newer_world_files_are_quarantined_and_never_overwritten()
    {
        var node = JsonSerializer.SerializeToNode(DefaultWorld.Create(), SandboxWorld.JsonOptions)!;
        node["version"] = WorldConfig.CurrentVersion + 1;
        await WriteWorld(node);
        var w = NewWorld();
        Assert.Single(Directory.GetFiles(_dir, "world.json.bad-*"));
        Assert.False(w.SavingDisabled);
    }

    [Fact]
    public async Task Boot_log_scans_the_one_wire_bus_and_readings_are_stale_until_online()
    {
        var w = NewWorld();
        await w.StartAsync(CancellationToken.None);
        var monitor = w.Devices.First(d => d.Config.Name == "Geyser Monitor");
        var expected = monitor.Config.Parts.Where(p => p.Part == "ds18b20").Select(p => DeviceDesign.OneWireHex(DeviceDesign.OneWireAddress(monitor.Config, p))).ToList();
        await Wait.UntilAsync(() => expected.All(a => monitor.SerialTail().Any(l => l.Contains(a) && l.Contains("DS18B20"))), TimeSpan.FromSeconds(15), "one_wire scan");
        Assert.True(monitor.ReadingsStale); // no broker here: never online
        var yaml = DeviceDesign.FirmwareConfig(monitor.Config, w.Config.Network);
        Assert.All(expected, a => Assert.Contains(a, yaml));

        var classic = w.Devices.First(d => d.Config.Board == "esp32-devkit");
        await Wait.UntilAsync(() => classic.SerialTail().Any(l => l.StartsWith("ets Jul 29 2019", StringComparison.Ordinal)), TimeSpan.FromSeconds(15), "classic ROM banner");
        Assert.DoesNotContain(classic.SerialTail(), l => l.StartsWith("ESP-ROM:ets", StringComparison.Ordinal));

        var entry = w.FeedSince(0).Last();
        Assert.NotEqual(default, entry.SimAt);
        Assert.Equal(TimeSpan.FromHours(w.Options.UtcOffsetHours), entry.SimAt.Offset);
    }

    [Fact]
    public async Task Provisioning_checks_credential_lengths()
    {
        var w = NewWorld();
        var kid = w.Config.Devices.First(d => !d.Provisioned).Id;
        await w.StartAsync(CancellationToken.None);
        var d = w.Device(kid)!;
        Assert.NotNull(await w.WithLock(() => d.Act("provision", new() { ["ssid"] = new string('x', 33) }, w.Env)));
        Assert.NotNull(await w.WithLock(() => d.Act("provision", new() { ["ssid"] = "HomeNet", ["password"] = new string('x', 65) }, w.Env)));
        Assert.Null(await w.WithLock(() => d.Act("provision", new() { ["ssid"] = "HomeNet", ["password"] = "sandbox-wifi" }, w.Env)));
    }

    [Fact]
    public async Task Design_is_recomputed_after_an_update_and_cached_otherwise()
    {
        var w = NewWorld();
        await w.StartAsync(CancellationToken.None);
        var d = w.Devices.First(x => x.Config.Name == "Hallway Sensor");
        var first = d.Design;
        Assert.Same(first, d.Design);
        Assert.Null(await w.WithLock(() => w.UpdateDevice(d.Config.Id, new DeviceDraft { SupplyMa = 500 })));
        Assert.NotSame(first, d.Design);
        Assert.Equal(500, d.Design.Power.SupplyMa);
    }
}

/// <summary>Device deletion against a real broker: nothing retained may survive it.</summary>
public sealed class ReviewRound2BrokerTests : IAsyncLifetime
{
    private TestBroker _broker = null!;
    private SandboxWorld _world = null!;
    private string _dir = null!;

    public async Task InitializeAsync()
    {
        _broker = await TestBroker.StartAsync();
        _dir = Path.Combine(Path.GetTempPath(), "has-sandbox-r2b-" + Guid.NewGuid().ToString("N")[..8]);
        _world = new SandboxWorld(Opts.Create(new SandboxOptions { DataPath = _dir, MqttHost = "127.0.0.1", MqttPort = _broker.Port, SensorIntervalSeconds = 1 }), NullLogger<SandboxWorld>.Instance);
        await _world.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _world.DisposeAsync();
        await _broker.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>Retained topics (non-empty payload) currently on the broker that contain <paramref name="needle"/>.</summary>
    private async Task<List<string>> RetainedAsync(string needle)
    {
        var found = new List<string>();
        using var client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += e =>
        {
            if (e.ApplicationMessage.Retain && e.ApplicationMessage.Payload.Length > 0 && e.ApplicationMessage.Topic.Contains(needle, StringComparison.OrdinalIgnoreCase))
                lock (found) found.Add(e.ApplicationMessage.Topic);
            return Task.CompletedTask;
        };
        await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", _broker.Port).WithClientId("probe-" + Guid.NewGuid().ToString("N")[..6]).Build());
        await client.SubscribeAsync("#");
        await Task.Delay(1000);
        await client.DisconnectAsync();
        lock (found) return [.. found];
    }

    [Fact]
    public async Task Deleting_a_rebooting_device_leaves_no_retained_ghost()
    {
        var soil = _world.Devices.First(d => d.Config.Name == "Garden Soil");
        await Wait.UntilAsync(() => soil.Stage == Stage.Online && soil.Firmware?.IsConnected == true, TimeSpan.FromSeconds(30), "online");
        Assert.NotEmpty(await RetainedAsync(soil.NodeName));
        // Reboot and delete while it is not connected: the old session is gone, the retained topics are not.
        await _world.WithLock(() => soil.Act("reboot", null, _world.Env));
        await Wait.UntilAsync(() => soil.Stage != Stage.Online, TimeSpan.FromSeconds(10), "rebooting");
        Assert.True(await _world.RemoveDeviceAsync(soil.Config.Id));
        Assert.Empty(await RetainedAsync(soil.NodeName));
    }

    [Fact]
    public async Task Deleting_an_online_device_clears_discovery_state_and_availability()
    {
        var hallway = _world.Devices.First(d => d.Config.Name == "Hallway Sensor");
        await Wait.UntilAsync(() => hallway.Stage == Stage.Online && hallway.Firmware?.IsConnected == true, TimeSpan.FromSeconds(30), "online");
        Assert.Contains(await RetainedAsync(hallway.NodeName), t => t.EndsWith("/status", StringComparison.Ordinal));
        Assert.True(await _world.RemoveDeviceAsync(hallway.Config.Id));
        Assert.Empty(await RetainedAsync(hallway.NodeName));
    }

    [Fact]
    public async Task Renaming_clears_the_old_discovery_before_the_reboot()
    {
        var hallway = _world.Devices.First(d => d.Config.Name == "Hallway Sensor");
        await Wait.UntilAsync(() => hallway.Stage == Stage.Online && hallway.Firmware?.IsConnected == true, TimeSpan.FromSeconds(30), "online");
        var oldTopics = hallway.Firmware!.DiscoveryTopics.ToList();
        var since = _world.FeedHead;
        Assert.Null(await _world.WithLock(() => _world.UpdateDevice(hallway.Config.Id, new DeviceDraft { Name = "Passage Sensor" })));
        // The firmware itself must have been replaced (Config.Name, and so NodeName, changes at once).
        await Wait.UntilAsync(() => hallway.Stage == Stage.Online && hallway.Firmware is EsphomeNode { NodeName: "passage-sensor", IsConnected: true }, TimeSpan.FromSeconds(30), "back online renamed");
        Assert.DoesNotContain(await RetainedAsync("/hallway-sensor/"), t => t.StartsWith("homeassistant/", StringComparison.Ordinal));
        // In order on the device's own session: every old discovery topic cleared, then 'offline', and only then the reboot.
        var feed = _world.FeedSince(since, 4000).Where(f => f.DeviceId == hallway.Config.Id).ToList();
        var clears = feed.Where(f => f.Packet is { Outbound: true, Retain: true, Payload: "" } pk && oldTopics.Contains(pk.Topic)).ToList();
        Assert.True(oldTopics.Order().SequenceEqual(clears.Select(f => f.Packet!.Topic).Order()), "every old discovery topic is cleared");
        var offline = feed.FindIndex(f => f.Packet is { Topic: "hallway-sensor/status", Payload: "offline" });
        var boot = feed.FindIndex(f => f.Line?.Contains("2nd stage bootloader") == true || f.Line?.StartsWith("ESP-ROM:", StringComparison.Ordinal) == true);
        Assert.True(offline > feed.IndexOf(clears[^1]), "offline after the clears");
        Assert.True(boot > offline, "reboot after the clean shutdown");
    }
}
