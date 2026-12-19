extern alias sandbox;
using HomeAutomation.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using sandbox::HomeAutomation.Sandbox.World;
using Opts = Microsoft.Extensions.Options.Options;

namespace HomeAutomation.Tests.Sandbox;

/// <summary>The sandbox's virtual devices against the real engine and MQTT adapters (in-process broker).</summary>
public sealed class SandboxEndToEndTests : IAsyncLifetime
{
    private EngineHarness _hub = null!;
    private SandboxWorld _world = null!;
    private string _dir = null!;

    public async Task InitializeAsync()
    {
        _hub = await EngineHarness.StartAsync();
        _dir = Path.Combine(Path.GetTempPath(), "has-sandbox-" + Guid.NewGuid().ToString("N")[..8]);
        _world = new SandboxWorld(Opts.Create(new SandboxOptions
        {
            DataPath = _dir, MqttHost = "127.0.0.1", MqttPort = _hub.Broker.Port, SensorIntervalSeconds = 1, TelePeriodSeconds = 2,
        }), NullLogger<SandboxWorld>.Instance);
        await _world.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _world.DisposeAsync();
        await _hub.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private VirtualDevice Named(string name) => _world.Devices.First(d => d.Config.Name == name);
    private static readonly TimeSpan Boot = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Default_house_boots_joins_wifi_and_is_discovered_by_the_engine()
    {
        var provisioned = _world.Config.Devices.Count(d => d.Provisioned);
        // Weak-signal devices may need a retry, like real ones.
        await Wait.UntilAsync(() => _hub.Registry.Count == provisioned, Boot, "all provisioned devices discovered");
        var hallway = Named("Hallway Sensor");
        Assert.Equal(Stage.Online, hallway.Stage);
        Assert.StartsWith("192.168.1.", hallway.Ip);
        Assert.Contains(hallway.SerialTail(), l => l.Contains("WiFi Connected!"));
        Assert.Contains(_world.Mdns, m => m.Host == "hallway-sensor.local");

        // Sensor data arrives in the engine and tracks the simulated room within the parts' accuracy.
        await Wait.UntilAsync(() => _hub.StateOf(hallway.HubId, "hallway_temperature:measurement") is double, Boot, "temperature reported");
        var reported = (double)_hub.StateOf(hallway.HubId, "hallway_temperature:measurement")!;
        Assert.InRange(reported, _world.Env.Room("hallway").Temperature - 2, _world.Env.Room("hallway").Temperature + 2);

        // The fresh board waits for Improv, then joins once given credentials.
        var kids = Named("Kids Room Sensor");
        Assert.Equal(Stage.Provisioning, kids.Stage);
        await kids.ActAsync("provision", new() { ["ssid"] = "HomeNet", ["password"] = "sandbox-wifi" }, _world.Env);
        await Wait.UntilAsync(() => _hub.Registry.Get(kids.HubId) is not null, Boot, "kids room sensor discovered after Improv");
    }

    [Fact]
    public async Task Router_outage_takes_devices_offline_in_the_engine_and_they_recover()
    {
        var kitchen = Named("Kitchen Light");
        await Wait.UntilAsync(() => _hub.Registry.Get(kitchen.HubId)?.Online == true, Boot, "kitchen light online");
        _world.Config.Network.RouterOn = false;
        await Wait.UntilAsync(() => _hub.Registry.Get(kitchen.HubId)?.Online == false, Boot, "LWT marks it offline");
        Assert.Contains(kitchen.Stage, new[] { Stage.WifiFailed, Stage.WifiScanning });
        _world.Config.Network.RouterOn = true;
        await Wait.UntilAsync(() => _hub.Registry.Get(kitchen.HubId)?.Online == true, Boot, "back online after the router returns");
    }

    [Fact]
    public async Task Wrong_wifi_password_fails_authentication()
    {
        var lamp = Named("Bedside Lamp");
        await Wait.UntilAsync(() => lamp.Stage == Stage.Online, Boot);
        await _world.UpdateDeviceAsync(lamp.Config.Id, new DeviceDraft { WifiPassword = "wrong" });
        await Wait.UntilAsync(() => lamp.Stage == Stage.WifiFailed && lamp.StageDetail!.Contains("wrong password"), Boot, "auth failure");
        Assert.Contains(lamp.SerialTail(), l => l.Contains("incorrect password"));
    }

    [Fact]
    public async Task Engine_command_reaches_the_relay_and_drives_the_geyser()
    {
        var geyser = Named("Geyser");
        await Wait.UntilAsync(() => _hub.Registry.Get(geyser.HubId)?.Online == true, Boot);
        _world.Env.Geysers[geyser.Config.Id].WaterTemp = 45;
        var result = await _hub.SendAsync(geyser.HubId, "relay:on_off", true);
        Assert.True(result.Success, result.Error);
        await Wait.UntilAsync(() => _world.Env.Geysers[geyser.Config.Id].Heating, Boot, "element heating");
        await Wait.UntilAsync(() => _hub.StateOf(geyser.HubId, "energy_power:measurement") is double w && w > 2900, Boot, "POW reports ~3 kW");
    }

    [Fact]
    public async Task Led_strip_on_a_small_supply_browns_out_and_reboots()
    {
        var strip = Named("Lounge LED Strip");
        await Wait.UntilAsync(() => _hub.Registry.Get(strip.HubId)?.Online == true, Boot);
        strip.Config.SupplyMa = 1000;
        strip.DesignChanged(); // a direct config edit (the API's UpdateDevice does this itself)
        await _hub.SendAsync(strip.HubId, "led_strip:on_off", true);
        await Wait.UntilAsync(() => strip.SerialTail().Any(l => l.Contains("Brownout detector was triggered")), Boot, "brownout");
        Assert.Equal(1, strip.Brownouts);
        await Wait.UntilAsync(() => strip.Stage == Stage.Online, Boot, "back after the reset");
        // The rebooted strip comes back dark; the hub hears it once the node republishes its state.
        await Wait.UntilAsync(() => Equals(_hub.StateOf(strip.HubId, "led_strip:on_off"), false), Boot, "hub sees the strip off after the reset");
    }

    [Fact]
    public async Task Removing_a_device_removes_it_from_the_engine()
    {
        var soil = Named("Garden Soil");
        await Wait.UntilAsync(() => _hub.Registry.Get(soil.HubId) is not null && soil.Stage == Stage.Online, Boot);
        await _world.RemoveDeviceAsync(soil.Config.Id);
        await Wait.UntilAsync(() => _hub.Registry.Get(soil.HubId) is null, Boot, "engine forgets the device");
    }
}
