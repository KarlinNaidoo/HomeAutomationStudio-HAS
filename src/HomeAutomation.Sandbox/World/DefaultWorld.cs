namespace HomeAutomation.Sandbox.World;

/// <summary>The starter house: a South African home with the hardware planned for the first build, plus a few extras.</summary>
public static class DefaultWorld
{
    private const string Ssid = "HomeNet";
    private const string Password = "sandbox-wifi";

    public static WorldConfig Create()
    {
        var rng = new Random(2026);
        var w = new WorldConfig
        {
            Network = new NetworkConfig { Ssid = Ssid, Password = Password },
            People = 3,
            Speed = 60,
            Rooms =
            [
                new() { Id = "lounge", Name = "Lounge", X = 0, Y = 0, W = 5, H = 4, Signal = -47, Insulation = 0.65, WindowLux = 420 },
                new() { Id = "kitchen", Name = "Kitchen", X = 5, Y = 0, W = 4, H = 3, Signal = -53, Insulation = 0.6, WindowLux = 380 },
                new() { Id = "main-bedroom", Name = "Main bedroom", X = 9, Y = 0, W = 3, H = 5, Signal = -64, Insulation = 0.7, WindowLux = 300 },
                new() { Id = "bathroom", Name = "Bathroom", X = 5, Y = 3, W = 2, H = 2, Signal = -67, Insulation = 0.6, WindowLux = 180 },
                new() { Id = "hallway", Name = "Hallway", X = 7, Y = 3, W = 2, H = 2, Signal = -56, Insulation = 0.7, WindowLux = 90 },
                new() { Id = "garage", Name = "Garage", X = 0, Y = 4, W = 4, H = 4, Signal = -78, Insulation = 0.3, WindowLux = 120 },
                new() { Id = "kids-room", Name = "Kids room", X = 4, Y = 5, W = 4, H = 3, Signal = -69, Insulation = 0.7, WindowLux = 320 },
                new() { Id = "garden", Name = "Garden", X = 8, Y = 5, W = 4, H = 3, Signal = -83, Insulation = 0, WindowLux = 60000, Outdoor = true },
            ],
        };

        // 2.5 m of 5 V pixels on a 5 V 10 A PSU: the planner adds power injection, fuses and a level shifter.
        var lounge = Esp("Lounge LED Strip", "lounge", "esp32-s3", rng, 10000,
            Part("strip", "ws2812b", "LED Strip", [("data", "GPIO16")], [("leds", 150), ("dataWireM", 0.5), ("feedWireM", 1.5)]),
            Part("button", "button", "Button", ("in", "GPIO15")),
            Part("wifi_signal", "wifi-signal", "WiFi Signal"));
        lounge.SupplyKind = "psu";
        w.Devices.Add(lounge);

        // 5 m of 12 V WS2815 on a 12 V PSU: the ESP needs a buck converter down to 5 V.
        var kitchen = Esp("Kitchen Cabinet Strip", "kitchen", "esp32-c6", rng, 8500,
            Part("strip", "ws2815", "Cabinet Strip", [("data", "GPIO18")], [("leds", 300), ("dataWireM", 3), ("feedWireM", 2)]),
            Part("wifi_signal", "wifi-signal", "WiFi Signal"));
        kitchen.SupplyKind = "psu";
        kitchen.SupplyVolts = 12;
        w.Devices.Add(kitchen);

        w.Devices.Add(Esp("Lounge Climate", "lounge", "esp32-c6", rng, 1000,
            Part("climate", "sht40", "Lounge", ("sda", "GPIO6"), ("scl", "GPIO7")),
            Part("light_level", "bh1750", "Lounge", ("sda", "GPIO6"), ("scl", "GPIO7")),
            Part("presence", "ld2410", "Lounge Presence", ("tx", "GPIO4"), ("rx", "GPIO5")),
            Part("wifi_signal", "wifi-signal", "WiFi Signal"),
            Part("uptime", "uptime", "Uptime")));

        w.Devices.Add(Esp("Hallway Sensor", "hallway", "esp32-c6", rng, 1000,
            Part("climate", "dht22", "Hallway", ("data", "GPIO3")),
            Part("motion", "hc-sr501", "Hallway Motion", ("out", "GPIO2"), opts: ("holdSeconds", 5)),
            Part("front_door", "reed", "Front Door", ("in", "GPIO10")),
            Part("wifi_signal", "wifi-signal", "WiFi Signal")));

        w.Devices.Add(Product("Kitchen Light", "kitchen", "sonoff-basic", rng));
        w.Devices.Add(Product("Geyser", "garage", "sonoff-pow", rng));

        w.Devices.Add(Esp("Geyser Monitor", "garage", "esp8266-d1mini", rng, 1000,
            Part("outlet_pipe", "ds18b20", "Geyser Outlet", ("data", "GPIO4"), opts: ("water", 1)),
            Part("garage_air", "ds18b20", "Garage Air", ("data", "GPIO4")),
            Part("wifi_signal", "wifi-signal", "WiFi Signal")));

        w.Devices.Add(Product("Garden", "garden", "sonoff-dual", rng));
        w.Devices.Add(Product("Bedside Lamp", "main-bedroom", "sonoff-b05", rng));

        w.Devices.Add(Esp("Garden Soil", "garden", "esp32-devkit", rng, 1000,
            Part("soil", "soil", "Lawn", ("aout", "GPIO34")),
            Part("weather", "bme280", "Outdoor", ("sda", "GPIO21"), ("scl", "GPIO22")),
            Part("wifi_signal", "wifi-signal", "WiFi Signal")));

        var pi = Esp("Garage Pi", "garage", "rpi-zero2w", rng, 2500,
            Part("garage", "bme280", "Garage", ("sda", "GPIO2"), ("scl", "GPIO3")),
            Part("garage_door", "reed", "Garage Door", ("in", "GPIO17")));
        pi.Firmware = "pi-agent";
        w.Devices.Add(pi);

        // A board fresh out of the box: no Wi-Fi yet, onboard it with Improv.
        var fresh = Esp("Kids Room Sensor", "kids-room", "esp32-c6", rng, 1000,
            Part("climate", "sht40", "Kids Room", ("sda", "GPIO6"), ("scl", "GPIO7")),
            Part("motion", "am312", "Kids Room Motion", ("out", "GPIO5")));
        fresh.Provisioned = false;
        fresh.WifiSsid = null;
        fresh.WifiPassword = null;
        w.Devices.Add(fresh);
        return w;
    }

    public static PartConfig Part(string id, string part, string name, params (string Role, string Pin)[] pins)
        => Part(id, part, name, pins, []);

    public static PartConfig Part(string id, string part, string name, (string Role, string Pin) pin, (string Key, double Value) opts)
        => Part(id, part, name, [pin], [opts]);

    public static PartConfig Part(string id, string part, string name, (string Role, string Pin)[] pins, (string Key, double Value)[] opts) => new()
    {
        Id = id,
        Part = part,
        Name = name,
        Pins = pins.ToDictionary(p => p.Role, p => p.Pin),
        Options = opts.ToDictionary(o => o.Key, o => o.Value),
    };

    private static DeviceConfig Esp(string name, string room, string board, Random rng, int supply, params PartConfig[] parts) => new()
    {
        Id = "dev-" + rng.Next(0x1000000, 0x7FFFFFFF).ToString("x8"),
        Name = name,
        RoomId = room,
        Board = board,
        Firmware = "esphome",
        Mac = NewMac(board, rng),
        Parts = [.. parts],
        SupplyMa = supply,
        WifiSsid = Ssid,
        WifiPassword = Password,
    };

    private static DeviceConfig Product(string name, string room, string board, Random rng) => new()
    {
        Id = "dev-" + rng.Next(0x1000000, 0x7FFFFFFF).ToString("x8"),
        Name = name,
        RoomId = room,
        Board = board,
        Firmware = "tasmota",
        Mac = NewMac(board, rng),
        Parts = ProductParts(board),
        SupplyMa = 1000,
        SupplyVolts = 230,
        SupplyKind = "mains",
        WifiSsid = Ssid,
        WifiPassword = Password,
    };

    /// <summary>The fixed hardware inside each Sonoff.</summary>
    public static List<PartConfig> ProductParts(string board) => board switch
    {
        // A 3 kW element (13 A) is too much for the POW's relay: it switches a contactor in the DB that carries the element.
        "sonoff-pow" => [new() { Id = "relay", Part = "relay", Name = "Geyser Element", Drives = "geyser", Options = new() { ["loadWatts"] = 3000, ["viaContactor"] = 1 } }],
        "sonoff-dual" =>
        [
            new() { Id = "relay1", Part = "relay", Name = "Garden Lights", Drives = "light", Options = new() { ["loadWatts"] = 80, ["lampLux"] = 40 } },
            new() { Id = "relay2", Part = "relay", Name = "Irrigation Pump", Drives = "pump", Options = new() { ["loadWatts"] = 370 } },
        ],
        "sonoff-b05" => [],
        _ => [new() { Id = "relay", Part = "relay", Name = "Light", Drives = "light", Options = new() { ["loadWatts"] = 40, ["lampLux"] = 250 } }],
    };

    /// <summary>A MAC address with the vendor prefix the real board ships with.</summary>
    public static string NewMac(string board, Random rng)
    {
        var oui = board switch
        {
            "esp32-s3" => "F412FA",
            "esp32-c6" => "404CCA",
            "esp32-devkit" => "240AC4",
            "esp8266-d1mini" => "C45BBE",
            "rpi-zero2w" or "rpi-4" => "D83ADD",
            _ => "DC4F22", // Sonoff (ITEAD) devices use Espressif's DC:4F:22 block
        };
        return oui + rng.Next(0, 0xFFFFFF).ToString("X6");
    }
}
