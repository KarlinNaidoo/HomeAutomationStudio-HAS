namespace HomeAutomation.Sandbox.World;

/// <summary>Settings for the sandbox service (section "Sandbox" in appsettings / env Sandbox__*).</summary>
public sealed class SandboxOptions
{
    public string DataPath { get; set; } = "data";
    public string MqttHost { get; set; } = "localhost";
    public int MqttPort { get; set; } = 1883;
    /// <summary>Hub (core gateway) API as reachable from the sandbox, used to check discovery.</summary>
    public string HubUrl { get; set; } = "http://localhost:8080";
    /// <summary>Analytics API as reachable from the sandbox, used to check that data is stored.</summary>
    public string AnalyticsUrl { get; set; } = "http://localhost:8090";
    /// <summary>Hub UI address for the person's browser (links in the sandbox UI).</summary>
    public string HubPublicUrl { get; set; } = "http://localhost:8080";
    /// <summary>Local time zone of the simulated house (South Africa = +2).</summary>
    public double UtcOffsetHours { get; set; } = 2;
    /// <summary>Real seconds between sensor reports from ESPHome nodes.</summary>
    public double SensorIntervalSeconds { get; set; } = 5;
    /// <summary>Real seconds between Tasmota telemetry (TelePeriod).</summary>
    public double TelePeriodSeconds { get; set; } = 10;
}

/// <summary>Everything the person configured in the sandbox. Saved to world.json.</summary>
public sealed class WorldConfig
{
    /// <summary>Schema version of world.json; files from a newer sandbox are not loaded (and not overwritten).</summary>
    public const int CurrentVersion = 2;
    /// <summary>A file without the field is version 1; the sandbox stamps <see cref="CurrentVersion"/> when it saves.</summary>
    public int Version { get; set; } = 1;
    public NetworkConfig Network { get; set; } = new();
    public List<RoomConfig> Rooms { get; set; } = [];
    public List<DeviceConfig> Devices { get; set; } = [];
    /// <summary>How many people live in the house (they walk around and trip motion sensors).</summary>
    public int People { get; set; } = 2;
    /// <summary>Simulated seconds per real second.</summary>
    public double Speed { get; set; } = 60;
    public bool Paused { get; set; }
    /// <summary>DHCP leases on the virtual LAN, MAC -> IP, so devices keep their address across restarts.</summary>
    public Dictionary<string, string> Leases { get; set; } = [];
}

/// <summary>The virtual home Wi-Fi router and the path to the hub's MQTT broker.</summary>
public sealed class NetworkConfig
{
    public string Ssid { get; set; } = "HomeNet";
    public string Password { get; set; } = "sandbox-wifi";
    public bool RouterOn { get; set; } = true;
    /// <summary>When false the virtual LAN blocks the broker (as if the hub were down or firewalled).</summary>
    public bool BrokerReachable { get; set; } = true;
    /// <summary>Flaky signal: RSSI swings and connections randomly drop.</summary>
    public bool Flaky { get; set; }
    /// <summary>Extra noise in dB subtracted from every device's signal (microwave, neighbours on the same channel).</summary>
    public int InterferenceDb { get; set; }
    public string Subnet { get; set; } = "192.168.1";
}

public sealed class RoomConfig
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    /// <summary>Wi-Fi signal strength (dBm) in this room before interference.</summary>
    public int Signal { get; set; } = -55;
    /// <summary>0 = outdoors, 1 = perfectly insulated.</summary>
    public double Insulation { get; set; } = 0.6;
    /// <summary>Daylight reaching the room at midday (lux).</summary>
    public double WindowLux { get; set; } = 350;
    public bool Outdoor { get; set; }
    /// <summary>Floor plan placement on a 12 x 8 grid.</summary>
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; } = 4;
    public int H { get; set; } = 3;
}

public sealed class DeviceConfig
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string RoomId { get; set; }
    public required string Mac { get; set; }
    /// <summary>Board id from the parts library (esp32-devkit, esp32-s3, esp32-c6, esp8266-d1mini, rpi-zero2w, sonoff-*).</summary>
    public required string Board { get; set; }
    /// <summary>esphome, tasmota or pi-agent.</summary>
    public required string Firmware { get; set; }
    public List<PartConfig> Parts { get; set; } = [];
    /// <summary>Rating of the power supply in mA at <see cref="SupplyVolts"/> (USB port = 500, 12 V 5 A PSU = 5000...).</summary>
    public int SupplyMa { get; set; } = 2000;
    /// <summary>Output voltage of the supply: 5 (USB / 5 V PSU), 12, 24, 3.7 (18650 cell) or 230 (mains).</summary>
    public double SupplyVolts { get; set; } = 5;
    /// <summary>usb, psu, mains or battery.</summary>
    public string SupplyKind { get; set; } = "usb";
    public bool Powered { get; set; } = true;
    /// <summary>False until Wi-Fi credentials are given over Improv (a fresh board out of the box).</summary>
    public bool Provisioned { get; set; } = true;
    /// <summary>Credentials stored on the device (may be wrong on purpose).</summary>
    public string? WifiSsid { get; set; }
    public string? WifiPassword { get; set; }
    /// <summary>Energy counted by a metering device (Sonoff POW total), kept across restarts.</summary>
    public double EnergyKwh { get; set; }
}

/// <summary>A component wired to a board.</summary>
public sealed class PartConfig
{
    /// <summary>ESPHome-style id, unique on the device (snake_case).</summary>
    public required string Id { get; set; }
    /// <summary>Part id from the parts library (dht22, ws2812b, relay...).</summary>
    public required string Part { get; set; }
    public required string Name { get; set; }
    /// <summary>Pin role -> board pin, e.g. data -> GPIO4, sda -> GPIO21.</summary>
    public Dictionary<string, string> Pins { get; set; } = [];
    /// <summary>Part options, e.g. leds = 60, loadWatts = 3000, holdSeconds = 5, interval = 10.</summary>
    public Dictionary<string, double> Options { get; set; } = [];
    /// <summary>What a relay drives: light, heater, pump, geyser, appliance.</summary>
    public string? Drives { get; set; }
}
