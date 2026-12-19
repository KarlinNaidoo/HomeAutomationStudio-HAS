namespace HomeAutomation.Sandbox.World;

[Flags]
public enum PinFlags
{
    None = 0,
    Input = 1,
    Output = 2,
    Adc1 = 4,
    Adc2 = 8,
    Strapping = 16,
    Flash = 32,
    Usb = 64,
    Uart0 = 128,
    OnboardLed = 256,
}

public sealed record PinInfo(string Name, PinFlags Flags, string? Note = null)
{
    public bool Has(PinFlags f) => (Flags & f) == f;
}

/// <summary>A microcontroller or single-board computer from the parts library.</summary>
public sealed record BoardSpec
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Chip { get; init; }
    public required string Family { get; init; } // esp32, esp8266, rpi
    public required string Summary { get; init; }
    /// <summary>ESPHome board id / Pi model string.</summary>
    public required string PlatformBoard { get; init; }
    public required IReadOnlyList<string> Firmwares { get; init; }
    public required IReadOnlyList<PinInfo> Pins { get; init; }
    /// <summary>Typical draw with Wi-Fi associated, mA at 5 V.</summary>
    public int IdleMa { get; init; }
    /// <summary>What the on-board 3.3 V regulator can supply (mA).</summary>
    public int Regulator3V3Ma { get; init; }
    /// <summary>The on-board 3.3 V regulator part.</summary>
    public string RegulatorName { get; init; } = "on-board LDO";
    /// <summary>Products: relay contact rating (A at 230 V AC, resistive) and the maker's stated maximum load (W).</summary>
    public double RelayRatingA { get; init; }
    public double MaxLoadWatts { get; init; }
    /// <summary>Multi-relay products: rating for all relays together (0 = the same as one relay).</summary>
    public double TotalRatingA { get; init; }
    public double TotalMaxWatts { get; init; }
    public string DefaultSda { get; init; } = "GPIO21";
    public string DefaultScl { get; init; } = "GPIO22";
    public bool HasBle { get; init; } = true;
    public bool Is5VTolerant { get; init; }
    /// <summary>Products (Sonoffs) come with fixed parts and cannot be rewired.</summary>
    public bool IsProduct { get; init; }
    public string? Radio { get; init; }
    public PinInfo? Pin(string name) => Pins.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

public enum PartInterface { Gpio, OneWire, I2c, Adc, LedStrip, Uart, Relay, Internal, PowerMeter }

/// <summary>What a sensor entity measures from the simulated environment.</summary>
public enum Quantity
{
    Temperature, Humidity, Pressure, Illuminance, Motion, Presence, Contact, Moisture, WaterTemperature,
    Power, Voltage, Current, Energy, WifiSignal, Uptime,
}

public enum EntityKind { Sensor, Binary, Light, Switch }

/// <summary>One entity a part exposes, with its datasheet behaviour.</summary>
public sealed record EntitySpec
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required EntityKind Kind { get; init; }
    public Quantity? Quantity { get; init; }
    public string? DeviceClass { get; init; }
    public string? Unit { get; init; }
    public int Decimals { get; init; } = 1;
    public double Min { get; init; } = double.MinValue;
    public double Max { get; init; } = double.MaxValue;
    /// <summary>Typical accuracy (+/-) in the entity's unit, or percent of reading when <see cref="RelativeAccuracy"/>.</summary>
    public double Accuracy { get; init; }
    public bool RelativeAccuracy { get; init; }
    /// <summary>Smallest step the part can report.</summary>
    public double Resolution { get; init; }
    /// <summary>Response time constant in seconds (the sensor lags the real value).</summary>
    public double LagSeconds { get; init; }
}

/// <summary>A component from the parts library.</summary>
public sealed record PartSpec
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Category { get; init; } // sensor, light, actuator, input, internal
    public required string Summary { get; init; }
    public required PartInterface Interface { get; init; }
    /// <summary>Pin roles to wire, e.g. ["data"], ["sda","scl"], ["sel","cf","cf1"].</summary>
    public IReadOnlyList<string> PinRoles { get; init; } = [];
    /// <summary>Roles the MCU drives (must be output-capable).</summary>
    public IReadOnlyList<string> OutputRoles { get; init; } = [];
    public string Supply { get; init; } = "3.3V";
    public double ActiveMa { get; init; }
    public int? I2cAddress { get; init; }
    public string? EsphomePlatform { get; init; }
    /// <summary>Minimum seconds between reads (datasheet).</summary>
    public double MinIntervalSeconds { get; init; }
    /// <summary>Chance that a read fails (DHT timing errors...).</summary>
    public double ReadFailureRate { get; init; }
    /// <summary>Seconds after power-on before readings are trustworthy (PIR settle time).</summary>
    public double WarmupSeconds { get; init; }
    public required IReadOnlyList<EntitySpec> Entities { get; init; }
    public IReadOnlyDictionary<string, double> DefaultOptions { get; init; } = new Dictionary<string, double>();
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>Works only on these board families (null = all).</summary>
    public IReadOnlyList<string>? Families { get; init; }
}

/// <summary>The sandbox's parts library: boards and components with their real-world behaviour.</summary>
public static class Catalog
{
    private const PinFlags Io = PinFlags.Input | PinFlags.Output;

    private static PinInfo P(string n, PinFlags f, string? note = null) => new(n, f, note);

    private static IReadOnlyList<PinInfo> Esp32Pins()
    {
        var pins = new List<PinInfo>();
        for (var g = 0; g <= 39; g++)
        {
            if (g is 20 or 24 or 28 or 29 or 30 or 31 or 37 or 38) continue; // not bonded out (GPIO37/38 are not on the DevKit V1 headers)
            var name = $"GPIO{g}";
            PinFlags f = Io;
            string? note = null;
            if (g is >= 6 and <= 11) { f = PinFlags.Flash; note = "connected to the SPI flash"; }
            if (g is >= 34) { f = PinFlags.Input; note = "input only, no internal pull-up"; }
            if (g is >= 32 and <= 39) f |= PinFlags.Adc1;
            if (g is 0 or 2 or 4 or 12 or 13 or 14 or 15 or 25 or 26 or 27) f |= PinFlags.Adc2;
            if (g is 0 or 2 or 5 or 12 or 15) { f |= PinFlags.Strapping; note = g == 12 ? "strapping pin: held high at boot it selects 1.8 V flash and the board won't boot" : "strapping pin: affects boot mode if pulled at reset"; }
            if (g is 1 or 3) { f |= PinFlags.Uart0; note = "UART0 TX/RX used by the serial log"; }
            if (g == 2) { f |= PinFlags.OnboardLed; note = "strapping pin, also the blue on-board LED"; }
            pins.Add(P(name, f, note));
        }
        return pins;
    }

    private static IReadOnlyList<PinInfo> Esp32S3Pins()
    {
        var pins = new List<PinInfo>();
        foreach (var g in Enumerable.Range(0, 22).Concat(Enumerable.Range(26, 23)))
        {
            var name = $"GPIO{g}";
            PinFlags f = Io;
            string? note = null;
            if (g is >= 26 and <= 32) { f = PinFlags.Flash; note = "used by flash"; }
            if (g is >= 33 and <= 37) { f = PinFlags.Flash; note = "used by octal PSRAM on N16R8 modules"; }
            if (g is >= 1 and <= 10) f |= PinFlags.Adc1;
            if (g is >= 11 and <= 20) f |= PinFlags.Adc2;
            if (g is 3 or 45 or 46) { f |= PinFlags.Strapping; note = "strapping pin"; }
            if (g == 0) { f |= PinFlags.Strapping; note = "strapping pin, must be high at boot (BOOT button)"; }
            if (g is 19 or 20) { f |= PinFlags.Usb; note = "native USB D-/D+"; }
            if (g is 43 or 44) { f |= PinFlags.Uart0; note = "UART0 TX/RX"; }
            if (g == 48) { f |= PinFlags.OnboardLed; note = "on-board WS2812 RGB LED on DevKitC-1 v1.0 (v1.1 moved it to GPIO38)"; }
            if (g == 38) { f |= PinFlags.OnboardLed; note = "on-board WS2812 RGB LED on DevKitC-1 v1.1 (v1.0 uses GPIO48)"; }
            pins.Add(P(name, f, note));
        }
        return pins;
    }

    private static IReadOnlyList<PinInfo> Esp32C6Pins()
    {
        var pins = new List<PinInfo>();
        for (var g = 0; g <= 23; g++)
        {
            if (g is >= 24) continue;
            PinFlags f = Io;
            string? note = null;
            if (g <= 6) f |= PinFlags.Adc1;
            // Strapping pins (ESP32-C6 datasheet): GPIO4 MTMS, GPIO5 MTDI, GPIO8, GPIO9 (BOOT, must be high), GPIO15.
            if (g is 4 or 5 or 8 or 15) { f |= PinFlags.Strapping; note = "strapping pin"; }
            if (g == 9) { f |= PinFlags.Strapping; note = "strapping pin, must be high at boot (BOOT button)"; }
            if (g == 8) { f |= PinFlags.OnboardLed; note = "strapping pin, on-board WS2812 RGB LED"; }
            if (g is 12 or 13) { f |= PinFlags.Usb; note = "USB-Serial-JTAG D-/D+"; }
            if (g is 16 or 17) { f |= PinFlags.Uart0; note = "UART0 TX/RX"; }
            pins.Add(P($"GPIO{g}", f, note));
        }
        return pins;
    }

    private static IReadOnlyList<PinInfo> Esp8266Pins() =>
    [
        P("GPIO0", Io | PinFlags.Strapping, "D3: strapping, must be high at boot (flash button)"),
        P("GPIO1", Io | PinFlags.Uart0, "TX: serial log"),
        P("GPIO2", Io | PinFlags.Strapping | PinFlags.OnboardLed, "D4: strapping, must be high at boot, on-board LED"),
        P("GPIO3", Io | PinFlags.Uart0, "RX: serial log"),
        P("GPIO4", Io, "D2: default I2C SDA"),
        P("GPIO5", Io, "D1: default I2C SCL"),
        P("GPIO12", Io, "D6"),
        P("GPIO13", Io, "D7"),
        P("GPIO14", Io, "D5"),
        P("GPIO15", Io | PinFlags.Strapping, "D8: strapping, must be low at boot"),
        P("GPIO16", Io, "D0: no interrupts or PWM, used for deep-sleep wake"),
        P("A0", PinFlags.Input | PinFlags.Adc1, "the only analog input (0 to 3.2 V on a D1 mini)"),
    ];

    private static IReadOnlyList<PinInfo> PiPins()
    {
        var pins = new List<PinInfo>();
        for (var g = 2; g <= 27; g++)
        {
            string? note = g switch
            {
                2 => "I2C1 SDA (1.8 k pull-up fitted)",
                3 => "I2C1 SCL (1.8 k pull-up fitted)",
                4 => "default 1-Wire pin (dtoverlay=w1-gpio)",
                14 => "UART TX",
                15 => "UART RX",
                18 => "PWM0, used for WS281x via the rpi_ws281x driver",
                _ => null,
            };
            pins.Add(P($"GPIO{g}", Io, note));
        }
        return pins;
    }

    private static readonly string[] EspFirmwares = ["esphome"];

    public static readonly IReadOnlyList<BoardSpec> Boards =
    [
        new()
        {
            Id = "esp32-devkit", Name = "ESP32 DevKit V1", Chip = "ESP32-D0WD-V3 (WROOM-32E)", Family = "esp32",
            Summary = "Dual-core 240 MHz, Wi-Fi 4 + Bluetooth 4.2, 4 MB flash. The classic all-rounder.",
            PlatformBoard = "esp32dev", Firmwares = EspFirmwares, Pins = Esp32Pins(), IdleMa = 110, Regulator3V3Ma = 400, RegulatorName = "AMS1117-3.3 LDO (about 400 mA usable from 5 V before it overheats)",
        },
        new()
        {
            Id = "esp32-s3", Name = "ESP32-S3-DevKitC-1 N16R8", Chip = "ESP32-S3 (16 MB flash, 8 MB PSRAM)", Family = "esp32",
            Summary = "Dual-core 240 MHz, Wi-Fi 4 + BLE 5, native USB. Your pick for mains-powered devices.",
            PlatformBoard = "esp32-s3-devkitc-1", Firmwares = EspFirmwares, Pins = Esp32S3Pins(), IdleMa = 100, Regulator3V3Ma = 800,
            DefaultSda = "GPIO8", DefaultScl = "GPIO9",
        },
        new()
        {
            Id = "esp32-c6", Name = "ESP32-C6-DevKitC-1 N8", Chip = "ESP32-C6 (RISC-V, 8 MB flash)", Family = "esp32",
            Summary = "Single-core 160 MHz, Wi-Fi 6, BLE 5, Thread/Zigbee radio. Your pick for sensors.",
            PlatformBoard = "esp32-c6-devkitc-1", Firmwares = EspFirmwares, Pins = Esp32C6Pins(), IdleMa = 75, Regulator3V3Ma = 800,
            DefaultSda = "GPIO6", DefaultScl = "GPIO7", Radio = "802.15.4 (Thread / Zigbee)",
        },
        new()
        {
            Id = "esp8266-d1mini", Name = "Wemos D1 mini (ESP8266)", Chip = "ESP8266EX (4 MB flash)", Family = "esp8266",
            Summary = "Single-core 80 MHz, Wi-Fi 4 only (no Bluetooth), one analog pin. Cheap and well supported.",
            PlatformBoard = "d1_mini", Firmwares = ["esphome", "tasmota"], Pins = Esp8266Pins(), IdleMa = 80, Regulator3V3Ma = 500, RegulatorName = "ME6211 / RT9013-class LDO (500 mA)",
            DefaultSda = "GPIO4", DefaultScl = "GPIO5", HasBle = false,
        },
        new()
        {
            Id = "rpi-zero2w", Name = "Raspberry Pi Zero 2 W", Chip = "BCM2710A1 (quad-core 1 GHz, 512 MB)", Family = "rpi",
            Summary = "Runs Linux. GPIO sensors through the HAS Pi agent. No analog inputs, 3.3 V logic.",
            PlatformBoard = "Raspberry Pi Zero 2 W", Firmwares = ["pi-agent"], Pins = PiPins(), IdleMa = 280, Regulator3V3Ma = 500,
            DefaultSda = "GPIO2", DefaultScl = "GPIO3",
        },
        new()
        {
            Id = "rpi-4", Name = "Raspberry Pi 4 Model B", Chip = "BCM2711 (quad-core 1.8 GHz)", Family = "rpi",
            Summary = "Runs Linux. More headroom for cameras or local processing. Needs a 3 A USB-C supply.",
            PlatformBoard = "Raspberry Pi 4 Model B", Firmwares = ["pi-agent"], Pins = PiPins(), IdleMa = 600, Regulator3V3Ma = 500,
            DefaultSda = "GPIO2", DefaultScl = "GPIO3",
        },
        Product("sonoff-basic", "Sonoff Basic R2", "ESP8285", "10 A (2200 W) relay in a box, mains powered (power supply inside).", 10, 2200),
        Product("sonoff-pow", "Sonoff POW R2", "ESP8266", "15 A (3500 W) relay with a CSE7766 power meter. A 3-4 kW geyser needs the 20 A POW Elite or a contactor.", 15, 3500),
        // Sonoff Dual R2: 10 A (2200 W) per gang, 15 A (3500 W) for both together.
        Product("sonoff-dual", "Sonoff Dual R2", "ESP8285", "Two independent relays (garden lights and pump), 10 A (2200 W) per gang, 15 A (3500 W) in total.", 10, 2200) with { TotalRatingA = 15, TotalMaxWatts = 3500 },
        Product("sonoff-b05", "Sonoff B05 RGB bulb", "ESP8285", "E27 RGB + white LED bulb running Tasmota.", 0, 0),
    ];

    private static BoardSpec Product(string id, string name, string chip, string summary, double ratingA, double maxWatts) => new()
    {
        Id = id, Name = name, Chip = chip, Family = "esp8266", Summary = summary, PlatformBoard = name, RelayRatingA = ratingA, MaxLoadWatts = maxWatts,
        Firmwares = ["tasmota"], Pins = [], IdleMa = 70, Regulator3V3Ma = 300, HasBle = false, IsProduct = true,
    };

    public static readonly IReadOnlyList<PartSpec> Parts =
    [
        new()
        {
            Id = "dht22", Name = "DHT22 / AM2302", Category = "sensor", Interface = PartInterface.Gpio, PinRoles = ["data"],
            Summary = "Cheap temperature + humidity sensor on a single-wire timing protocol.", Supply = "3.3-5V", ActiveMa = 1.5,
            EsphomePlatform = "dht", MinIntervalSeconds = 2, ReadFailureRate = 0.03,
            Entities =
            [
                new() { Key = "temperature", Label = "Temperature", Kind = EntityKind.Sensor, Quantity = Quantity.Temperature, DeviceClass = "temperature", Unit = "°C", Min = -40, Max = 80, Accuracy = 0.5, Resolution = 0.1, LagSeconds = 8 },
                new() { Key = "humidity", Label = "Humidity", Kind = EntityKind.Sensor, Quantity = Quantity.Humidity, DeviceClass = "humidity", Unit = "%", Min = 0, Max = 100, Accuracy = 2.5, Resolution = 0.1, LagSeconds = 6 },
            ],
            Notes = ["Reads no faster than every 2 s.", "Timing-sensitive: some reads fail with 'Requesting data from DHT failed'.", "Needs a 10 k pull-up on the data line (often on the breakout)."],
        },
        new()
        {
            Id = "sht40", Name = "SHT40", Category = "sensor", Interface = PartInterface.I2c, PinRoles = ["sda", "scl"], I2cAddress = 0x44,
            Summary = "Precise I2C temperature + humidity sensor from Sensirion.", Supply = "3.3V", ActiveMa = 0.5, EsphomePlatform = "sht4x", MinIntervalSeconds = 0.01,
            Entities =
            [
                new() { Key = "temperature", Label = "Temperature", Kind = EntityKind.Sensor, Quantity = Quantity.Temperature, DeviceClass = "temperature", Unit = "°C", Decimals = 2, Min = -40, Max = 125, Accuracy = 0.2, Resolution = 0.01, LagSeconds = 2 },
                new() { Key = "humidity", Label = "Humidity", Kind = EntityKind.Sensor, Quantity = Quantity.Humidity, DeviceClass = "humidity", Unit = "%", Decimals = 1, Min = 0, Max = 100, Accuracy = 1.8, Resolution = 0.01, LagSeconds = 4 },
            ],
            Notes = ["I2C address 0x44 (SHT40-AD1B, the usual one) or 0x45 (SHT40-BD1B): check the part marking and set address: in ESPHome.", "Very low self-heating."],
        },
        new()
        {
            Id = "bme280", Name = "BME280", Category = "sensor", Interface = PartInterface.I2c, PinRoles = ["sda", "scl"], I2cAddress = 0x76,
            Summary = "Temperature, humidity and barometric pressure in one I2C chip.", Supply = "3.3V", ActiveMa = 0.7, EsphomePlatform = "bme280_i2c", MinIntervalSeconds = 0.05,
            Entities =
            [
                new() { Key = "temperature", Label = "Temperature", Kind = EntityKind.Sensor, Quantity = Quantity.Temperature, DeviceClass = "temperature", Unit = "°C", Min = -40, Max = 85, Accuracy = 1.0, Resolution = 0.01, LagSeconds = 3 },
                new() { Key = "humidity", Label = "Humidity", Kind = EntityKind.Sensor, Quantity = Quantity.Humidity, DeviceClass = "humidity", Unit = "%", Min = 0, Max = 100, Accuracy = 3, Resolution = 0.01, LagSeconds = 4 },
                new() { Key = "pressure", Label = "Pressure", Kind = EntityKind.Sensor, Quantity = Quantity.Pressure, DeviceClass = "atmospheric_pressure", Unit = "hPa", Min = 300, Max = 1100, Accuracy = 1, Resolution = 0.0018 },
            ],
            Notes = ["Address 0x76 (SDO to GND) or 0x77.", "Reads about 1 °C high when the board heats it; mount it away from the ESP.", "Many boards sold as 'BME280' carry a BMP280 (chip id 0x58, no humidity): ESPHome logs the chip id; a BME280 is 0x60."],
        },
        new()
        {
            Id = "ds18b20", Name = "DS18B20 (waterproof probe)", Category = "sensor", Interface = PartInterface.OneWire, PinRoles = ["data"],
            Summary = "1-Wire digital thermometer. Several can share one pin. Put the probe in air or on the geyser outlet pipe.",
            Supply = "3.3-5V", ActiveMa = 1.5, EsphomePlatform = "dallas_temp", MinIntervalSeconds = 0.75,
            DefaultOptions = new Dictionary<string, double> { ["water"] = 0 },
            Entities =
            [
                new() { Key = "temperature", Label = "Temperature", Kind = EntityKind.Sensor, Quantity = Quantity.Temperature, DeviceClass = "temperature", Unit = "°C", Decimals = 2, Min = -55, Max = 125, Accuracy = 0.5, Resolution = 0.0625, LagSeconds = 10 },
            ],
            Notes = ["12-bit conversion takes 750 ms (0.0625 °C steps).", "Needs a 4.7 k pull-up between data and 3.3 V.", "Set option water = 1 to strap it to the geyser's hot water pipe."],
        },
        new()
        {
            Id = "bh1750", Name = "BH1750", Category = "sensor", Interface = PartInterface.I2c, PinRoles = ["sda", "scl"], I2cAddress = 0x23,
            Summary = "Ambient light sensor in lux.", Supply = "3.3-5V", ActiveMa = 0.12, EsphomePlatform = "bh1750", MinIntervalSeconds = 0.12,
            Entities =
            [
                new() { Key = "illuminance", Label = "Illuminance", Kind = EntityKind.Sensor, Quantity = Quantity.Illuminance, DeviceClass = "illuminance", Unit = "lx", Decimals = 0, Min = 0, Max = 65535, Accuracy = 20, RelativeAccuracy = true, Resolution = 1, LagSeconds = 0.2 },
            ],
            Notes = ["Address 0x23 (ADDR low) or 0x5C.", "+/-20 % typical accuracy, 1 lx resolution in high-res mode."],
        },
        new()
        {
            Id = "hc-sr501", Name = "HC-SR501 PIR", Category = "sensor", Interface = PartInterface.Gpio, PinRoles = ["out"],
            Summary = "Passive infrared motion sensor. Sees movement, not people sitting still.", Supply = "5V", ActiveMa = 0.065,
            EsphomePlatform = "gpio", WarmupSeconds = 60,
            DefaultOptions = new Dictionary<string, double> { ["holdSeconds"] = 5 },
            Entities = [new() { Key = "motion", Label = "Motion", Kind = EntityKind.Binary, Quantity = Quantity.Motion, DeviceClass = "motion" }],
            Notes = ["Needs 5 V supply (4.5 to 20 V); the output is 3.3 V, safe for the ESP.", "Settles for about 60 s after power-on and may false-trigger meanwhile.", "Hold time is set with the Tx potentiometer (about 3 s to 5 min)."],
        },
        new()
        {
            Id = "am312", Name = "AM312 mini PIR", Category = "sensor", Interface = PartInterface.Gpio, PinRoles = ["out"],
            Summary = "Tiny 3.3 V motion sensor with a fixed 2 s hold.", Supply = "3.3V", ActiveMa = 0.015, EsphomePlatform = "gpio", WarmupSeconds = 10,
            DefaultOptions = new Dictionary<string, double> { ["holdSeconds"] = 2 },
            Entities = [new() { Key = "motion", Label = "Motion", Kind = EntityKind.Binary, Quantity = Quantity.Motion, DeviceClass = "motion" }],
            Notes = ["Fixed ~2 s hold, shorter range (3 to 5 m) than the HC-SR501."],
        },
        new()
        {
            Id = "ld2410", Name = "HLK-LD2410 mmWave", Category = "sensor", Interface = PartInterface.Uart, PinRoles = ["tx", "rx"], OutputRoles = ["tx"],
            Summary = "24 GHz radar that detects people even when they sit still.", Supply = "5V", ActiveMa = 80, EsphomePlatform = "ld2410",
            Entities = [new() { Key = "presence", Label = "Presence", Kind = EntityKind.Binary, Quantity = Quantity.Presence, DeviceClass = "occupancy" }],
            Notes = ["UART at 256000 baud.", "Detects breathing-level movement, unlike a PIR."],
        },
        new()
        {
            Id = "reed", Name = "MC-38 reed switch", Category = "sensor", Interface = PartInterface.Gpio, PinRoles = ["in"],
            Summary = "Magnetic door/window contact.", Supply = "passive", ActiveMa = 0, EsphomePlatform = "gpio",
            Entities = [new() { Key = "contact", Label = "Contact", Kind = EntityKind.Binary, Quantity = Quantity.Contact, DeviceClass = "door" }],
            Notes = ["Wire between the pin and GND with INPUT_PULLUP; open door = magnet away = HIGH."],
        },
        new()
        {
            Id = "soil", Name = "Capacitive soil moisture v1.2", Category = "sensor", Interface = PartInterface.Adc, PinRoles = ["aout"],
            Summary = "Analog soil moisture probe. Needs an ADC pin.", Supply = "3.3-5V", ActiveMa = 5, EsphomePlatform = "adc", MinIntervalSeconds = 0.01,
            Entities = [new() { Key = "moisture", Label = "Soil moisture", Kind = EntityKind.Sensor, Quantity = Quantity.Moisture, DeviceClass = "moisture", Unit = "%", Decimals = 0, Min = 0, Max = 100, Accuracy = 4, Resolution = 1, LagSeconds = 20 }],
            Notes = ["On an ESP32 use an ADC1 pin: ADC2 can't be read while Wi-Fi is on.", "Raspberry Pis have no ADC; add an ADS1115.", "Some v1.2 probes use an NE555 instead of a TLC555: they need 5 V, and on a D1 mini their output must stay below 3.2 V at A0 (check it with a multimeter, in water)."],
        },
        new()
        {
            Id = "ws2812b", Name = "WS2812B addressable LED strip", Category = "light", Interface = PartInterface.LedStrip, PinRoles = ["data"], OutputRoles = ["data"],
            Summary = "Individually addressable RGB LEDs, 5 V. Each LED draws up to 60 mA at full white (worst case).", Supply = "5V", ActiveMa = 1,
            EsphomePlatform = "esp32_rmt_led_strip",
            DefaultOptions = new Dictionary<string, double> { ["leds"] = 60, ["perMeter"] = 60, ["dataWireM"] = 0.3, ["feedWireM"] = 1, ["feeds"] = 0, ["ohmPerM"] = 0.14 },
            Entities = [new() { Key = "light", Label = "", Kind = EntityKind.Light }],
            Notes = ["Data line expects 0.7 x 5 V = 3.5 V; 3.3 V from an ESP is marginal. Use a 74AHCT125 level shifter.", "Budget 60 mA per LED at full white as the worst case (60 LEDs = 3.6 A); power the strip from its own 5 V supply.", "5 V strips lose voltage fast: inject power every 1 to 2 m at 60 LEDs/m or the far end turns orange.", "Add a 330 ohm resistor on data and a 1000 uF capacitor across the supply at each feed point.", "Each pixel regenerates the data signal, so long strips need power injection, not data repeaters."],
        },
        new()
        {
            Id = "ws2815", Name = "WS2815 12 V addressable LED strip", Category = "light", Interface = PartInterface.LedStrip, PinRoles = ["data"], OutputRoles = ["data"],
            Summary = "12 V addressable RGB strip with a backup data line. About 40% of the current of a 5 V strip, so far less voltage drop.", Supply = "12V", ActiveMa = 1,
            EsphomePlatform = "esp32_rmt_led_strip",
            DefaultOptions = new Dictionary<string, double> { ["leds"] = 300, ["perMeter"] = 60, ["dataWireM"] = 0.3, ["feedWireM"] = 1, ["feeds"] = 0, ["ohmPerM"] = 0.14 },
            Entities = [new() { Key = "light", Label = "", Kind = EntityKind.Light }],
            Notes = ["About 25 mA per pixel at 12 V: 18 W per metre at 60 LEDs/m (1.5 A/m).", "Needs a 12 V supply; the ESP needs a buck converter down to 5 V.", "The backup data line (BI) keeps the rest of the strip working if one pixel dies; tie the first pixel's BI to GND.", "Data is still 5 V logic: use a 74AHCT125 from a 3.3 V ESP.", "On an ESP8266 use the neopixelbus WS2813 variant (same timing)."],
        },
        new()
        {
            Id = "relay", Name = "5 V relay module (SRD-05VDC)", Category = "actuator", Interface = PartInterface.Relay, PinRoles = ["in"], OutputRoles = ["in"],
            Summary = "Switches a mains load (lamp, small pump). Contacts rated 10 A resistive: keep heaters under 5 A and motors or LED drivers under 2.5 A.", Supply = "5V", ActiveMa = 72, EsphomePlatform = "gpio",
            DefaultOptions = new Dictionary<string, double> { ["loadWatts"] = 60, ["ratingA"] = 10 },
            Entities = [new() { Key = "relay", Label = "", Kind = EntityKind.Switch }],
            Notes = ["The coil draws about 70 mA from 5 V while on.", "Most modules are active-low: set inverted: true.", "An active-low opto module with VCC on 5 V won't release from a 3.3 V GPIO (3.3 V high still leaves ~1.7 V across the opto LED): remove the JD-VCC jumper, VCC to 3.3 V, JD-VCC to 5 V; or use a 3.3 V-trigger module, or an NPN/logic MOSFET with a 1N4148 flyback diode."],
        },
        new()
        {
            Id = "hlw8012", Name = "HLW8012 power meter", Category = "sensor", Interface = PartInterface.PowerMeter, PinRoles = ["sel", "cf", "cf1"], OutputRoles = ["sel"],
            Summary = "Measures the power drawn through the device's relay (as in smart plugs).", Supply = "5V", ActiveMa = 3, EsphomePlatform = "hlw8012",
            Entities =
            [
                new() { Key = "power", Label = "Power", Kind = EntityKind.Sensor, Quantity = Quantity.Power, DeviceClass = "power", Unit = "W", Min = 0, Max = 4000, Accuracy = 1, RelativeAccuracy = true, Resolution = 0.1 },
                new() { Key = "voltage", Label = "Voltage", Kind = EntityKind.Sensor, Quantity = Quantity.Voltage, DeviceClass = "voltage", Unit = "V", Min = 0, Max = 300, Accuracy = 1, RelativeAccuracy = true, Resolution = 0.1 },
                new() { Key = "current", Label = "Current", Kind = EntityKind.Sensor, Quantity = Quantity.Current, DeviceClass = "current", Unit = "A", Decimals = 2, Min = 0, Max = 16, Accuracy = 1, RelativeAccuracy = true, Resolution = 0.01 },
                new() { Key = "energy", Label = "Energy", Kind = EntityKind.Sensor, Quantity = Quantity.Energy, DeviceClass = "energy", Unit = "kWh", Decimals = 3, Min = 0, Resolution = 0.001 },
            ],
            Notes = ["Reads the relay on the same device.", "SA mains: 230 V nominal, +/-10% (207 to 253 V).", "Non-isolated: the ESP and all its pins sit at mains potential. Never connect USB or serial while it is on mains; flash it unplugged.", "CF/CF1 are 5 V outputs: divide them (10 k / 20 k) for a 3.3 V ESP."],
        },
        new()
        {
            Id = "button", Name = "Push button", Category = "input", Interface = PartInterface.Gpio, PinRoles = ["in"],
            Summary = "Momentary button that toggles the device's first light or relay (on_press: toggle).", Supply = "passive", EsphomePlatform = "gpio",
            Entities = [],
            Notes = ["Wire to GND, INPUT_PULLUP, inverted: true."],
        },
        new()
        {
            Id = "wifi-signal", Name = "Wi-Fi signal (built-in)", Category = "internal", Interface = PartInterface.Internal,
            Summary = "Reports the board's own RSSI. No wiring.", EsphomePlatform = "wifi_signal",
            Entities = [new() { Key = "rssi", Label = "", Kind = EntityKind.Sensor, Quantity = Quantity.WifiSignal, DeviceClass = "signal_strength", Unit = "dBm", Decimals = 0, Resolution = 1 }],
        },
        new()
        {
            Id = "uptime", Name = "Uptime (built-in)", Category = "internal", Interface = PartInterface.Internal,
            Summary = "Seconds since boot. Resets show up as drops. No wiring.", EsphomePlatform = "uptime",
            Entities = [new() { Key = "uptime", Label = "", Kind = EntityKind.Sensor, Quantity = Quantity.Uptime, DeviceClass = "duration", Unit = "s", Decimals = 0, Resolution = 1 }],
        },
    ];

    public static BoardSpec? Board(string id) => Boards.FirstOrDefault(b => b.Id == id);
    public static PartSpec? Part(string id) => Parts.FirstOrDefault(p => p.Id == id);
}
