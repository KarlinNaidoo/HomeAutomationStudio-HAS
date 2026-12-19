using System.Text.Json;
using System.Text.Json.Nodes;
using HomeAutomation.Sandbox.World;

namespace HomeAutomation.Sandbox;

/// <summary>
/// Builds the JSON the sandbox UI renders. Call it under the world lock (<see cref="SandboxWorld.ReadAsync{T}"/>) and
/// serialise there too: it reads live dictionaries the tick changes. Wi-Fi passwords are never included.
/// </summary>
public static class Snapshot
{
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { DictionaryKeyPolicy = null };

    public static object Network(NetworkConfig n) => new
    {
        ssid = n.Ssid,
        hasPassword = !string.IsNullOrEmpty(n.Password),
        routerOn = n.RouterOn,
        brokerReachable = n.BrokerReachable,
        flaky = n.Flaky,
        interferenceDb = n.InterferenceDb,
        subnet = n.Subnet,
    };

    /// <summary>A device's configuration without its stored Wi-Fi password.</summary>
    public static JsonObject Config(DeviceConfig c, NetworkConfig net)
    {
        var o = JsonSerializer.SerializeToNode(c, ConfigJson)!.AsObject();
        o.Remove("wifiPassword");
        o["hasWifiPassword"] = !string.IsNullOrEmpty(c.WifiPassword);
        o["wifiMatchesRouter"] = c.WifiSsid == net.Ssid && (c.WifiPassword ?? "") == (net.Password ?? "");
        return o;
    }

    public static object World(SandboxWorld w, HubProbe? probe)
    {
        var env = w.Env;
        var devices = w.Devices.ToList();
        return new
        {
            simTime = env.SimNow,
            speed = w.Config.Speed,
            paused = w.Config.Paused,
            people = w.Config.People,
            outdoor = Math.Round(env.Outdoor, 1),
            daylight = Math.Round(env.Daylight, 2),
            pressure = Math.Round(env.Pressure, 1),
            mains = Math.Round(env.MainsVoltage, 1),
            network = Network(w.Config.Network),
            broker = $"{w.Options.MqttHost}:{w.Options.MqttPort}",
            hub = probe?.Status,
            hubUrl = w.Options.HubPublicUrl,
            rooms = w.Config.Rooms.Select(r =>
            {
                var s = env.Room(r.Id);
                return new
                {
                    config = r,
                    temperature = Math.Round(s.Temperature, 2),
                    humidity = Math.Round(s.Humidity, 1),
                    lux = Math.Round(s.Lux),
                    soil = Math.Round(s.Soil, 1),
                    occupants = env.People.Where(p => p.RoomId == r.Id).Select(p => p.Name).ToList(),
                    motion = (DateTimeOffset.UtcNow - s.LastMotion).TotalSeconds < 5,
                    tempHistory = s.TempHistory.ToArray(),
                    humidityHistory = s.HumidityHistory.ToArray(),
                };
            }).ToList(),
            away = env.People.Where(p => p.RoomId is null).Select(p => p.Name).ToList(),
            events = env.Events.TakeLast(12).Reverse().ToList(),
            geysers = env.Geysers.ToDictionary(g => g.Key, g => new
            {
                waterTemp = Math.Round(g.Value.WaterTemp, 1),
                setpoint = g.Value.Setpoint,
                heating = g.Value.Heating,
                relayOn = g.Value.RelayOn,
                thermostatClosed = g.Value.ThermostatClosed,
            }),
            devices = devices.Select(d => Device(d, w)).ToList(),
            mdns = w.Mdns,
            leases = w.Leases.Select(kv => new { mac = kv.Key, ip = kv.Value, device = devices.FirstOrDefault(d => d.Config.Mac == kv.Key)?.Config.Name }).OrderBy(x => x.ip, StringComparer.Ordinal).ToList(),
        };
    }

    public static object Device(VirtualDevice d, SandboxWorld w)
    {
        var design = d.Design;
        return new
        {
            id = d.Config.Id,
            config = Config(d.Config, w.Config.Network),
            boardName = d.Board.Name,
            nodeName = d.NodeName,
            hostname = d.Hostname,
            hubId = d.HubId,
            stage = d.Stage.ToString(),
            stageDetail = d.StageDetail,
            reached = d.ReachedStages().Select(s => s.ToString()).ToList(),
            ip = d.Ip,
            rssi = d.Rssi,
            bootedAt = d.BootedAt,
            onlineSince = d.OnlineSince,
            boots = d.Boots,
            brownouts = d.Brownouts,
            currentMa = Math.Round(d.CurrentMa),
            mqttConnected = d.Firmware?.IsConnected == true,
            readings = new Dictionary<string, object?>(d.Readings),
            readingsStale = d.ReadingsStale,
            readingsAt = d.ReadingsAt,
            contacts = new Dictionary<string, bool>(d.Contacts),
            hub = d.Hub,
            power = design.Power,
            circuit = d.Circuit,
            issues = design.Issues,
        };
    }
}
