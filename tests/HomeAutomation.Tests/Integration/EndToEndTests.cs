using System.Diagnostics;
using HomeAutomation.Adapters.Mqtt;
using HomeAutomation.Core.Automation;
using HomeAutomation.Core.Model;
using HomeAutomation.Simulator;
using HomeAutomation.Tests.Infrastructure;
using System.Text.Json;
using Xunit.Abstractions;

namespace HomeAutomation.Tests.Integration;

/// <summary>Real broker + real adapters + simulated firmware. Nothing is mocked between the hub and the "devices".</summary>
public class EndToEndTests(ITestOutputHelper output)
{
    private const string Strip = "mqtt:a0b1c2d3e4f5";
    private const string Hall = "mqtt:c6c6c6000001";
    private const string Kitchen = "tasmota:DC4F22A1B2C3";
    private const string Geyser = "tasmota:DC4F22D4E5F6";
    private const string Garden = "tasmota:DC4F22778899";
    private const string Bulb = "tasmota:DC4F22112233";

    private static async Task<(EngineHarness, SimulatedHome)> StartHomeAsync()
    {
        var h = await EngineHarness.StartAsync();
        var home = new SimulatedHome();
        await home.ConnectAllAsync("127.0.0.1", h.Broker.Port);
        await Wait.UntilAsync(() => h.Registry.Count == 6, because: "all six simulated devices discovered");
        return (h, home);
    }

    [Fact]
    public async Task Discovers_esphome_and_sonoff_devices_with_correct_capabilities()
    {
        var sw = Stopwatch.StartNew();
        var (h, home) = await StartHomeAsync();
        output.WriteLine($"Discovered 6 devices in {sw.ElapsedMilliseconds} ms");
        await using var _ = h;
        await using var __ = home;

        var strip = h.Registry.Get(Strip)!.Descriptor;
        Assert.Equal("led-strip", strip.Name);
        Assert.Equal("espressif", strip.Manufacturer);
        Assert.Equal(
            ["led_strip:on_off", "led_strip:brightness", "led_strip:color_rgb", "led_strip:effect", "wifi_signal:measurement"],
            strip.Capabilities.Select(c => c.Id));
        Assert.Equal("dBm", strip.FindCapability("wifi_signal:measurement")!.Unit);

        var hall = h.Registry.Get(Hall)!.Descriptor;
        Assert.Equal(["motion:binary_state", "temperature:measurement"], hall.Capabilities.Select(c => c.Id));

        Assert.Equal(["relay:on_off"], h.Registry.Get(Kitchen)!.Descriptor.Capabilities.Select(c => c.Id));
        Assert.Equal(["relay1:on_off", "relay2:on_off"], h.Registry.Get(Garden)!.Descriptor.Capabilities.Select(c => c.Id));
        Assert.Equal(["light:on_off", "light:brightness", "light:color_rgb"], h.Registry.Get(Bulb)!.Descriptor.Capabilities.Select(c => c.Id));

        await Wait.UntilAsync(() => h.Registry.Get(Geyser)!.Descriptor.FindCapability("energy_power:measurement") is not null);
        var geyser = h.Registry.Get(Geyser)!.Descriptor;
        Assert.Equal("W", geyser.FindCapability("energy_power:measurement")!.Unit);
        Assert.Equal("kWh", geyser.FindCapability("energy_total:measurement")!.Unit);
        Assert.Equal("Sonoff Pow R2", geyser.Model);

        await Wait.UntilAsync(() => h.StateOf(Hall, "temperature:measurement") is 21.5);
        Assert.All(h.Registry.All(), d => Assert.True(d.Online));
    }

    [Fact]
    public async Task Controls_the_esphome_led_strip()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;

        Assert.True((await h.SendAsync(Strip, "led_strip:on_off", true)).Success);
        await Wait.UntilAsync(() => home.LedStrip.On && h.StateOf(Strip, "led_strip:on_off") is true);

        await h.SendAsync(Strip, "led_strip:brightness", 50.0);
        await Wait.UntilAsync(() => home.LedStrip.Brightness == 128);
        await Wait.UntilAsync(() => h.StateOf(Strip, "led_strip:brightness") is 50.2);

        await h.SendAsync(Strip, "led_strip:color_rgb", "#ff0080");
        await Wait.UntilAsync(() => home.LedStrip.Color == (255, 0, 128));
        await Wait.UntilAsync(() => h.StateOf(Strip, "led_strip:color_rgb") is RgbColor { R: 255, G: 0, B: 128 });

        await h.SendAsync(Strip, "led_strip:effect", "Rainbow");
        await Wait.UntilAsync(() => h.StateOf(Strip, "led_strip:effect") is "Rainbow");
        Assert.False((await h.SendAsync(Strip, "led_strip:effect", "Disco")).Success);

        await h.SendAsync(Strip, "led_strip:on_off", false);
        await Wait.UntilAsync(() => !home.LedStrip.On && h.StateOf(Strip, "led_strip:on_off") is false);
    }

    [Fact]
    public async Task Controls_sonoff_relays_lights_and_reads_energy()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;

        await h.SendAsync(Kitchen, "relay:on_off", true);
        await Wait.UntilAsync(() => home.KitchenLight.Power() && h.StateOf(Kitchen, "relay:on_off") is true);

        await h.SendAsync(Garden, "relay2:on_off", true);
        await Wait.UntilAsync(() => home.Garden.Power(2) && h.StateOf(Garden, "relay2:on_off") is true);
        Assert.False(home.Garden.Power(1));

        await h.SendAsync(Bulb, "light:brightness", 30.0);
        await Wait.UntilAsync(() => home.LoungeBulb.Dimmer == 30 && h.StateOf(Bulb, "light:brightness") is 30.0);
        await h.SendAsync(Bulb, "light:color_rgb", new Dictionary<string, object?> { ["r"] = 0, ["g"] = 255, ["b"] = 0 } as IReadOnlyDictionary<string, object?>);
        await Wait.UntilAsync(() => h.StateOf(Bulb, "light:color_rgb") is RgbColor { R: 0, G: 255, B: 0 });

        home.Geyser.LoadWatts = 3000;
        await h.SendAsync(Geyser, "relay:on_off", true);
        await Wait.UntilAsync(() => h.StateOf(Geyser, "energy_power:measurement") is 3000.0);
        await h.SendAsync(Geyser, "relay:on_off", false);
        await Wait.UntilAsync(() => h.StateOf(Geyser, "energy_power:measurement") is 0.0);
    }

    [Fact]
    public async Task Physical_button_presses_are_reflected()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;

        await home.KitchenLight.PressButtonAsync();
        await Wait.UntilAsync(() => h.StateOf(Kitchen, "relay:on_off") is true);
        await home.LedStrip.PressButtonAsync();
        await Wait.UntilAsync(() => h.StateOf(Strip, "led_strip:on_off") is true);
    }

    [Fact]
    public async Task Power_cut_marks_device_offline_and_reboot_brings_it_back()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;

        await home.KitchenLight.PowerCutAsync();
        await home.LedStrip.PowerCutAsync();
        await Wait.UntilAsync(() => !h.Registry.Get(Kitchen)!.Online && !h.Registry.Get(Strip)!.Online, because: "LWT received");
        Assert.Equal("device is offline", (await h.SendAsync(Kitchen, "relay:on_off", true)).Error);

        await home.KitchenLight.ConnectAsync("127.0.0.1", h.Broker.Port);
        await home.LedStrip.ConnectAsync("127.0.0.1", h.Broker.Port);
        await Wait.UntilAsync(() => h.Registry.Get(Kitchen)!.Online && h.Registry.Get(Strip)!.Online);
        Assert.True((await h.SendAsync(Kitchen, "relay:on_off", true)).Success);
        await Wait.UntilAsync(() => home.KitchenLight.Power());
    }

    [Fact]
    public async Task Hub_recovers_after_broker_restart()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;

        foreach (var d in home.All) d.AutoReconnect = true;
        await h.Broker.RestartAsync(TimeSpan.FromMilliseconds(300));
        await Wait.UntilAsync(() => h.Mqtt.ReconnectCount >= 1 && h.Mqtt.IsConnected, TimeSpan.FromSeconds(10), "hub reconnects");

        // Devices reconnect on their own (like real firmware) and re-announce; the broker lost all retained state.
        await Wait.UntilAsync(() => home.All.All(d => d.IsConnected), TimeSpan.FromSeconds(10), "devices reconnect");
        await Wait.UntilAsync(() => h.Registry.All().All(d => d.Online));
        Assert.True((await h.SendAsync(Kitchen, "relay:on_off", true)).Success);
        await Wait.UntilAsync(() => home.KitchenLight.Power(), because: "subscriptions restored after reconnect");
        await home.KitchenLight.PressButtonAsync();
        await Wait.UntilAsync(() => h.StateOf(Kitchen, "relay:on_off") is false);
    }

    [Fact]
    public async Task Motion_automation_turns_on_the_strip_end_to_end()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;

        h.Automations.Upsert(new AutomationRule
        {
            Id = "hall-motion",
            Trigger = new StateMatch { DeviceId = Hall, CapabilityId = "motion:binary_state", EqualTo = JsonDocument.Parse("true").RootElement },
            Actions = [
                new AutomationAction { DeviceId = Strip, CapabilityId = "led_strip:on_off", Value = JsonDocument.Parse("true").RootElement },
                new AutomationAction { DeviceId = Kitchen, CapabilityId = "relay:on_off", Value = JsonDocument.Parse("true").RootElement },
            ],
        });

        var sw = Stopwatch.StartNew();
        await home.HallwaySensor.SetMotionAsync(true);
        await Wait.UntilAsync(() => home.LedStrip.On && home.KitchenLight.Power());
        output.WriteLine($"Motion -> lights on (sensor -> broker -> hub -> broker -> 2 devices) in {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.True(sw.ElapsedMilliseconds < 500);
    }

    [Fact]
    public async Task Command_round_trip_latency_is_low()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;

        var samples = new List<double>();
        for (var i = 0; i < 200; i++)
        {
            var target = i % 2 == 0;
            var sw = Stopwatch.StartNew();
            await h.SendAsync(Kitchen, "relay:on_off", target);
            await Wait.UntilAsync(() => h.StateOf(Kitchen, "relay:on_off") is bool b && b == target);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }
        samples.Sort();
        var p50 = samples[samples.Count / 2];
        var p95 = samples[(int)(samples.Count * 0.95)];
        output.WriteLine($"Command -> device -> state confirmed: p50 {p50:F2} ms, p95 {p95:F2} ms, max {samples[^1]:F2} ms");
        Assert.True(p95 < 50, $"p95 {p95} ms");
    }

    [Fact]
    public async Task Garbage_on_the_wire_does_not_break_anything()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;

        await h.Mqtt.PublishAsync("homeassistant/light/evil/x/config", "{not json");
        await h.Mqtt.PublishAsync("homeassistant/sensor/evil/y/config", "{\"stat_t\":\"evil/y\"}");
        await h.Mqtt.PublishAsync("evil/y", "\u0000\u0001");
        await h.Mqtt.PublishAsync("tasmota/discovery/BAD/config", "[]");
        await h.Mqtt.PublishAsync("tele/sonoff_kitchen/STATE", "{{{{");
        await h.Mqtt.PublishAsync("tele/sonoff_geyser/SENSOR", "null");
        await h.Mqtt.PublishAsync("led-strip/light/led_strip/state", "{\"state\":42,\"brightness\":\"x\"}");

        await h.SendAsync(Kitchen, "relay:on_off", true);
        await Wait.UntilAsync(() => h.StateOf(Kitchen, "relay:on_off") is true, because: "pipeline still healthy");
        Assert.All(h.Engine.Health().Values, a => Assert.Equal(Core.Adapters.HealthStatus.Healthy, a.Status));
    }

    [Fact]
    public async Task Removing_discovery_config_removes_the_device()
    {
        var (h, home) = await StartHomeAsync();
        await using var _ = h;
        await using var __ = home;
        await h.Mqtt.PublishAsync("tasmota/discovery/DC4F22A1B2C3/config", "", retain: true);
        await Wait.UntilAsync(() => h.Registry.Get(Kitchen) is null);
        await h.Mqtt.PublishAsync("homeassistant/sensor/hallway-sensor/temperature/config", "", retain: true);
        await Wait.UntilAsync(() => h.Registry.Get(Hall)?.Descriptor.Capabilities.Count == 1);
    }
}
