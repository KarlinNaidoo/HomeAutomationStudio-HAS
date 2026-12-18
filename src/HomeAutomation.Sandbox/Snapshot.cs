using HomeAutomation.Sandbox.World;

namespace HomeAutomation.Sandbox;

/// <summary>Builds the JSON the sandbox UI renders.</summary>
public static class Snapshot
{
    public static object World(SandboxWorld w, HubProbe probe)
    {
        var env = w.Env;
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
            network = w.Config.Network,
            broker = $"{w.Options.MqttHost}:{w.Options.MqttPort}",
            hub = probe.Status,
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
            devices = w.Devices.Select(d => Device(d, w)).ToList(),
            mdns = w.Mdns,
            leases = w.Leases.Select(kv => new { mac = kv.Key, ip = kv.Value, device = w.Devices.FirstOrDefault(d => d.Config.Mac == kv.Key)?.Config.Name }).OrderBy(x => x.ip, StringComparer.Ordinal).ToList(),
        };
    }

    public static object Device(VirtualDevice d, SandboxWorld w) => new
    {
        id = d.Config.Id,
        config = d.Config,
        boardName = d.Board.Name,
        nodeName = d.NodeName,
        hostname = d.Hostname,
        hubId = d.HubId,
        stage = d.Stage.ToString(),
        stageDetail = d.StageDetail,
        reached = d.Reached.Select(s => s.ToString()).ToList(),
        ip = d.Ip,
        rssi = d.Rssi,
        bootedAt = d.BootedAt,
        onlineSince = d.OnlineSince,
        boots = d.Boots,
        brownouts = d.Brownouts,
        currentMa = Math.Round(d.CurrentMa),
        mqttConnected = d.Firmware?.IsConnected == true,
        readings = d.Readings,
        contacts = d.Contacts,
        hub = d.Hub,
        power = DeviceDesign.Power(d.Config),
        circuit = d.Circuit,
        issues = DeviceDesign.Validate(d.Config),
    };
}
