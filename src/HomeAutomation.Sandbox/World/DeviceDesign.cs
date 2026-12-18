using System.Globalization;
using System.Text;

namespace HomeAutomation.Sandbox.World;

public sealed record DesignIssue(string Level, string Message, string? PartId = null);

/// <summary>An entity the finished firmware will expose, derived from a wired part.</summary>
public sealed record DesignedEntity(string ObjectId, string Name, PartConfig Part, PartSpec Spec, EntitySpec Entity);

public sealed record PowerBudget(int IdleMa, int PeakMa, int SupplyMa, string Summary);

/// <summary>Electrical and firmware rules for a board + parts design: pins, buses, power, firmware support.</summary>
public static class DeviceDesign
{
    public static IReadOnlyList<DesignedEntity> Entities(DeviceConfig d)
    {
        var list = new List<DesignedEntity>();
        foreach (var p in d.Parts)
        {
            if (Catalog.Part(p.Part) is not { } spec) continue;
            foreach (var e in spec.Entities)
            {
                var single = spec.Entities.Count == 1;
                var objectId = single ? p.Id : $"{p.Id}_{e.Key}";
                var name = single || string.IsNullOrEmpty(e.Label) ? p.Name : $"{p.Name} {e.Label}";
                list.Add(new DesignedEntity(objectId, name, p, spec, e));
            }
        }
        return list;
    }

    public static double Option(PartConfig p, PartSpec spec, string key, double fallback = 0)
        => p.Options.TryGetValue(key, out var v) ? v : spec.DefaultOptions.TryGetValue(key, out var dv) ? dv : fallback;

    public static PowerBudget Power(DeviceConfig d)
    {
        var board = Catalog.Board(d.Board);
        double idle = board?.IdleMa ?? 100, peak = idle + 140; // Wi-Fi TX bursts
        foreach (var p in d.Parts)
        {
            if (Catalog.Part(p.Part) is not { } spec) continue;
            if (spec.Interface == PartInterface.LedStrip)
            {
                var leds = Option(p, spec, "leds", 60);
                idle += leds * 1.0;
                peak += leds * 60.0;
            }
            else if (spec.Interface == PartInterface.Relay)
            {
                peak += spec.ActiveMa;
            }
            else
            {
                idle += spec.ActiveMa;
                peak += spec.ActiveMa;
            }
        }
        var plan = Circuit.Plan(d);
        var src = plan.Rails.FirstOrDefault(r => r.Id == "src");
        if (src is not null && board?.IsProduct != true)
        {
            var srcMa = src.PeakA * 1000;
            return new PowerBudget((int)idle, (int)peak, d.SupplyMa, srcMa > d.SupplyMa
                ? $"Peak {src.PeakA:0.00} A from the {plan.Supply} is more than it can give: expect brownout resets at full brightness."
                : $"Peak {src.PeakA:0.00} A of {d.SupplyMa / 1000.0:0.0} A from the {plan.Supply}.");
        }
        var summary = peak > d.SupplyMa
            ? $"Peak {peak / 1000:0.00} A is more than the {d.SupplyMa / 1000.0:0.0} A supply: expect brownout resets at full brightness."
            : $"Peak {peak / 1000:0.00} A of {d.SupplyMa / 1000.0:0.0} A available.";
        return new PowerBudget((int)idle, (int)peak, d.SupplyMa, summary);
    }

    public static IReadOnlyList<DesignIssue> Validate(DeviceConfig d)
    {
        var issues = new List<DesignIssue>();
        var board = Catalog.Board(d.Board);
        if (board is null) return [new("error", $"Unknown board '{d.Board}'.")];
        if (!board.Firmwares.Contains(d.Firmware))
            issues.Add(new("error", $"{board.Name} can't run {FirmwareName(d.Firmware)}. Supported: {string.Join(", ", board.Firmwares.Select(FirmwareName))}."));
        if (board.IsProduct) return issues;

        var used = new Dictionary<string, List<(PartConfig Part, PartSpec Spec, string Role)>>(StringComparer.OrdinalIgnoreCase);
        var i2cAddresses = new Dictionary<int, PartConfig>();
        (string? Sda, string? Scl) i2cBus = (null, null);
        var ids = new HashSet<string>();

        foreach (var p in d.Parts)
        {
            if (!ids.Add(p.Id)) issues.Add(new("error", $"Two parts share the id '{p.Id}'.", p.Id));
            if (Catalog.Part(p.Part) is not { } spec) { issues.Add(new("error", $"Unknown part '{p.Part}'.", p.Id)); continue; }
            if (spec.Families is { } fam && !fam.Contains(board.Family))
                issues.Add(new("error", $"{spec.Name} isn't supported on {board.Name}.", p.Id));

            foreach (var role in spec.PinRoles)
            {
                if (!p.Pins.TryGetValue(role, out var pinName) || string.IsNullOrWhiteSpace(pinName))
                {
                    issues.Add(new("error", $"{p.Name}: wire the '{role}' pin.", p.Id));
                    continue;
                }
                var pin = board.Pin(pinName);
                if (pin is null) { issues.Add(new("error", $"{p.Name}: {board.Name} has no {pinName}.", p.Id)); continue; }
                if (!used.TryGetValue(pin.Name, out var users)) used[pin.Name] = users = [];
                users.Add((p, spec, role));

                if (pin.Has(PinFlags.Flash)) issues.Add(new("error", $"{p.Name}: {pin.Name} is {pin.Note}. Using it crashes the board.", p.Id));
                var isOutput = spec.OutputRoles.Contains(role);
                if (isOutput && !pin.Has(PinFlags.Output)) issues.Add(new("error", $"{p.Name}: {pin.Name} is input only and can't drive '{role}'.", p.Id));
                if (spec.Interface == PartInterface.Adc)
                {
                    if (board.Family == "rpi") issues.Add(new("error", $"{p.Name}: Raspberry Pis have no analog inputs. Add an ADS1115 I2C ADC.", p.Id));
                    else if (pin.Has(PinFlags.Adc2)) issues.Add(new("error", $"{p.Name}: {pin.Name} is on ADC2, which can't be read while Wi-Fi is on. Pick an ADC1 pin.", p.Id));
                    else if (!pin.Has(PinFlags.Adc1)) issues.Add(new("error", $"{p.Name}: {pin.Name} has no ADC. Pick an analog pin.", p.Id));
                }
                if (spec.Interface == PartInterface.I2c)
                {
                    if (role == "sda") i2cBus.Sda ??= pin.Name;
                    if (role == "scl") i2cBus.Scl ??= pin.Name;
                    if ((role == "sda" && !string.Equals(i2cBus.Sda, pin.Name, StringComparison.OrdinalIgnoreCase))
                        || (role == "scl" && !string.Equals(i2cBus.Scl, pin.Name, StringComparison.OrdinalIgnoreCase)))
                        issues.Add(new("warning", $"{p.Name}: put all I2C parts on one bus ({i2cBus.Sda}/{i2cBus.Scl}).", p.Id));
                }
                if (pin.Has(PinFlags.Strapping))
                    issues.Add(new(pin.Name == "GPIO12" && board.Id == "esp32-devkit" ? "error" : "warning", $"{p.Name}: {pin.Name} is a {pin.Note}.", p.Id));
                if (pin.Has(PinFlags.Usb)) issues.Add(new("warning", $"{p.Name}: {pin.Name} is {pin.Note}; you lose USB flashing and logs.", p.Id));
                if (pin.Has(PinFlags.Uart0)) issues.Add(new("warning", $"{p.Name}: {pin.Name} is {pin.Note}; set logger baud_rate: 0.", p.Id));
                if (pin.Has(PinFlags.OnboardLed)) issues.Add(new("info", $"{p.Name}: {pin.Name} also drives the {pin.Note}.", p.Id));
                if (pin.Has(PinFlags.Input) && !pin.Has(PinFlags.Output) && spec.Interface is PartInterface.Gpio && role == "in" && board.Family == "esp32")
                    issues.Add(new("warning", $"{p.Name}: {pin.Name} has no internal pull-up; add a 10 k resistor to 3.3 V.", p.Id));
            }

            if (spec.I2cAddress is { } addr)
            {
                if (i2cAddresses.TryGetValue(addr, out var other))
                    issues.Add(new("error", $"{p.Name} and {other.Name} both use I2C address 0x{addr:X2}.", p.Id));
                else i2cAddresses[addr] = p;
            }

            if (spec.Interface == PartInterface.LedStrip)
            {
                if (board.Family == "rpi" && p.Pins.GetValueOrDefault("data") is { } dp && !dp.Equals("GPIO18", StringComparison.OrdinalIgnoreCase))
                    issues.Add(new("error", $"{p.Name}: on a Raspberry Pi the WS281x driver needs GPIO18 (PWM).", p.Id));
                if (!board.Is5VTolerant)
                    issues.Add(new("info", $"{p.Name}: 3.3 V data is below the strip's 3.5 V threshold, so the plan includes a 74AHCT125 level shifter (U7).", p.Id));
            }
            if (spec.Supply == "5V" && board.Family != "rpi")
                issues.Add(new("info", $"{p.Name}: needs 5 V; take it from the 5V/VIN pin, not 3V3.", p.Id));
            if (spec.Interface == PartInterface.PowerMeter && !d.Parts.Any(x => Catalog.Part(x.Part)?.Interface == PartInterface.Relay))
                issues.Add(new("warning", $"{p.Name}: there is no relay on this device to measure.", p.Id));
            if (spec.Id == "ld2410" && board.Id == "esp8266-d1mini")
                issues.Add(new("warning", $"{p.Name}: 256000 baud on the ESP8266's software UART is unreliable.", p.Id));
        }

        foreach (var (pin, users) in used)
        {
            if (users.Count < 2) continue;
            var allI2c = users.All(u => u.Spec.Interface == PartInterface.I2c);
            var allOneWire = users.All(u => u.Spec.Interface == PartInterface.OneWire);
            if (!allI2c && !allOneWire)
                issues.Add(new("error", $"{pin} is wired to {string.Join(" and ", users.Select(u => $"{u.Part.Name} ({u.Role})").Distinct())}.", users[0].Part.Id));
        }

        issues.AddRange(Circuit.Plan(d).Issues);
        if (d.Firmware == "esphome" && !d.Parts.Any(p => Catalog.Part(p.Part)?.Entities.Count > 0))
            issues.Add(new("info", "This device has no entities yet; the hub will see nothing to control."));
        return issues;
    }

    public static string FirmwareName(string fw) => fw switch
    {
        "esphome" => "ESPHome",
        "tasmota" => "Tasmota",
        "pi-agent" => "HAS Pi agent",
        _ => fw,
    };

    /// <summary>The config to flash: ESPHome YAML, Tasmota console commands or the Pi agent's config.</summary>
    public static string FirmwareConfig(DeviceConfig d, NetworkConfig net)
    {
        var board = Catalog.Board(d.Board);
        var node = NodeName(d);
        var sb = new StringBuilder();
        if (d.Firmware == "tasmota")
        {
            sb.AppendLine($"# Tasmota console commands for {d.Name} ({board?.Name})");
            sb.AppendLine("# Flash Tasmota, join its tasmota-XXXX hotspot, set Wi-Fi, then paste into Console:");
            sb.AppendLine($"Backlog SSID1 {net.Ssid}; Password1 <wifi password>; MqttHost <hub IP>; MqttPort 1883; Topic {node}; DeviceName {d.Name}; FriendlyName1 {d.Name}; SetOption19 0; TelePeriod 10");
            return sb.ToString();
        }
        if (d.Firmware == "pi-agent")
        {
            sb.AppendLine($"# /etc/has-agent/config.yaml for {d.Name} ({board?.Name})");
            sb.AppendLine($"node: {node}");
            sb.AppendLine("mqtt:\n  broker: <hub IP>\n  port: 1883\n  discovery_prefix: homeassistant");
            sb.AppendLine("entities:");
            foreach (var p in d.Parts)
            {
                var spec = Catalog.Part(p.Part);
                sb.AppendLine($"  - id: {p.Id}\n    part: {p.Part}\n    name: {p.Name}");
                foreach (var (role, pin) in p.Pins) sb.AppendLine($"    {role}: {pin}");
                if (spec?.I2cAddress is { } a) sb.AppendLine($"    address: 0x{a:X2}");
            }
            return sb.ToString();
        }

        var family = board?.Family ?? "esp32";
        sb.AppendLine($"# ESPHome config generated by the HAS sandbox for {d.Name}.");
        sb.AppendLine("# Flash with: esphome run " + node + ".yaml");
        sb.AppendLine("esphome:");
        sb.AppendLine($"  name: {node}");
        sb.AppendLine($"  friendly_name: {d.Name}");
        sb.AppendLine();
        if (family == "esp8266")
            sb.AppendLine($"esp8266:\n  board: {board?.PlatformBoard}");
        else
            sb.AppendLine($"esp32:\n  board: {board?.PlatformBoard}\n  framework:\n    type: esp-idf");
        sb.AppendLine();
        sb.AppendLine("logger:\nota:\n  - platform: esphome\n    password: !secret ota_password\n");
        sb.AppendLine("wifi:\n  ssid: !secret wifi_ssid\n  password: !secret wifi_password\n  ap: {}\n\ncaptive_portal:\nimprov_serial:");
        if (board?.HasBle == true) sb.AppendLine("esp32_improv:\n  authorizer: none");
        sb.AppendLine();
        sb.AppendLine("mqtt:\n  broker: !secret mqtt_broker\n  discovery: true\n  discovery_retain: true\n  topic_prefix: " + node);
        sb.AppendLine();

        var parts = d.Parts.Select(p => (Part: p, Spec: Catalog.Part(p.Part))).Where(x => x.Spec is not null).Select(x => (x.Part, Spec: x.Spec!)).ToList();
        var i2c = parts.FirstOrDefault(x => x.Spec.Interface == PartInterface.I2c);
        if (i2c.Part is not null)
            sb.AppendLine($"i2c:\n  sda: {i2c.Part.Pins.GetValueOrDefault("sda")}\n  scl: {i2c.Part.Pins.GetValueOrDefault("scl")}\n  scan: true\n");
        var ow = parts.Where(x => x.Spec.Interface == PartInterface.OneWire).Select(x => x.Part.Pins.GetValueOrDefault("data")).Distinct().ToList();
        if (ow.Count > 0)
        {
            sb.AppendLine("one_wire:");
            foreach (var pin in ow) sb.AppendLine($"  - platform: gpio\n    pin: {pin}");
            sb.AppendLine();
        }
        var uart = parts.FirstOrDefault(x => x.Spec.Interface == PartInterface.Uart);
        if (uart.Part is not null)
            sb.AppendLine($"uart:\n  tx_pin: {uart.Part.Pins.GetValueOrDefault("tx")}\n  rx_pin: {uart.Part.Pins.GetValueOrDefault("rx")}\n  baud_rate: 256000\n  parity: NONE\n  stop_bits: 1\n\nld2410:\n");

        var sensors = new StringBuilder();
        var binaries = new StringBuilder();
        var lights = new StringBuilder();
        var switches = new StringBuilder();
        var firstOutput = parts.FirstOrDefault(x => x.Spec.Interface is PartInterface.LedStrip or PartInterface.Relay).Part?.Id;
        foreach (var (p, spec) in parts)
        {
            var interval = Option(p, spec, "interval", 10);
            switch (spec.Id)
            {
                case "dht22":
                    sensors.AppendLine($"  - platform: dht\n    model: AM2302\n    pin: {p.Pins.GetValueOrDefault("data")}\n    temperature:\n      name: {p.Name} Temperature\n    humidity:\n      name: {p.Name} Humidity\n    update_interval: {interval}s");
                    break;
                case "sht40":
                    sensors.AppendLine($"  - platform: sht4x\n    temperature:\n      name: {p.Name} Temperature\n    humidity:\n      name: {p.Name} Humidity\n    update_interval: {interval}s");
                    break;
                case "bme280":
                    sensors.AppendLine($"  - platform: bme280_i2c\n    address: 0x76\n    temperature:\n      name: {p.Name} Temperature\n    humidity:\n      name: {p.Name} Humidity\n    pressure:\n      name: {p.Name} Pressure\n    update_interval: {interval}s");
                    break;
                case "ds18b20":
                    sensors.AppendLine($"  - platform: dallas_temp\n    name: {p.Name} Temperature\n    resolution: 12\n    update_interval: {interval}s");
                    break;
                case "bh1750":
                    sensors.AppendLine($"  - platform: bh1750\n    name: {p.Name} Illuminance\n    address: 0x23\n    update_interval: {interval}s");
                    break;
                case "soil":
                    sensors.AppendLine($"  - platform: adc\n    pin: {p.Pins.GetValueOrDefault("aout")}\n    name: {p.Name} Soil moisture\n    unit_of_measurement: \"%\"\n    attenuation: 12db\n    filters:\n      - calibrate_linear:\n          - 2.80 -> 0.0   # dry, in air\n          - 1.20 -> 100.0 # in water\n    update_interval: {interval}s");
                    break;
                case "wifi-signal":
                    sensors.AppendLine($"  - platform: wifi_signal\n    name: {p.Name}\n    update_interval: 60s");
                    break;
                case "uptime":
                    sensors.AppendLine($"  - platform: uptime\n    name: {p.Name}");
                    break;
                case "hlw8012":
                    var relay = parts.FirstOrDefault(x => x.Spec.Interface == PartInterface.Relay).Part;
                    sensors.AppendLine($"  - platform: hlw8012\n    sel_pin:\n      number: {p.Pins.GetValueOrDefault("sel")}\n      inverted: true\n    cf_pin: {p.Pins.GetValueOrDefault("cf")}\n    cf1_pin: {p.Pins.GetValueOrDefault("cf1")}\n    power:\n      name: {p.Name} Power\n    voltage:\n      name: {p.Name} Voltage\n    current:\n      name: {p.Name} Current\n    energy:\n      name: {p.Name} Energy\n    update_interval: {interval}s   # measures {relay?.Name ?? "the relay"}");
                    break;
                case "hc-sr501":
                case "am312":
                    binaries.AppendLine($"  - platform: gpio\n    pin: {p.Pins.GetValueOrDefault("out")}\n    name: {p.Name}\n    device_class: motion");
                    break;
                case "ld2410":
                    binaries.AppendLine($"  - platform: ld2410\n    has_target:\n      name: {p.Name}");
                    break;
                case "reed":
                    binaries.AppendLine($"  - platform: gpio\n    pin:\n      number: {p.Pins.GetValueOrDefault("in")}\n      mode: INPUT_PULLUP\n    name: {p.Name}\n    device_class: door");
                    break;
                case "button":
                    binaries.AppendLine($"  - platform: gpio\n    pin:\n      number: {p.Pins.GetValueOrDefault("in")}\n      mode: INPUT_PULLUP\n      inverted: true\n    name: {p.Name}\n    internal: true\n    on_press:\n      - {(parts.Any(x => x.Part.Id == firstOutput && x.Spec.Interface == PartInterface.LedStrip) ? "light" : "switch")}.toggle: {firstOutput ?? "none"}");
                    break;
                case "ws2812b":
                    var platform = family == "esp8266" ? "neopixelbus\n    variant: WS2812\n    method: ESP8266_UART1" : family == "rpi" ? "rpi_ws281x" : "esp32_rmt_led_strip\n    chipset: WS2812\n    rgb_order: GRB";
                    lights.AppendLine($"  - platform: {platform}\n    id: {p.Id}\n    name: {p.Name}\n    pin: {p.Pins.GetValueOrDefault("data")}\n    num_leds: {Option(p, spec, "leds", 60).ToString(CultureInfo.InvariantCulture)}\n    restore_mode: RESTORE_DEFAULT_OFF\n    effects:\n      - addressable_rainbow:\n          name: Rainbow\n      - addressable_color_wipe:\n          name: Color Wipe\n      - addressable_twinkle:\n          name: Twinkle");
                    break;
                case "relay":
                    switches.AppendLine($"  - platform: gpio\n    id: {p.Id}\n    name: {p.Name}\n    pin:\n      number: {p.Pins.GetValueOrDefault("in")}\n      inverted: true\n    restore_mode: RESTORE_DEFAULT_OFF   # drives: {p.Drives ?? "appliance"}, {Option(p, spec, "loadWatts", 60).ToString(CultureInfo.InvariantCulture)} W");
                    break;
            }
        }
        if (sensors.Length > 0) sb.Append("sensor:\n").Append(sensors).AppendLine();
        if (binaries.Length > 0) sb.Append("binary_sensor:\n").Append(binaries).AppendLine();
        if (lights.Length > 0) sb.Append("light:\n").Append(lights).AppendLine();
        if (switches.Length > 0) sb.Append("switch:\n").Append(switches).AppendLine();
        return sb.ToString().TrimEnd() + "\n";
    }

    public static string NodeName(DeviceConfig d)
    {
        var sb = new StringBuilder();
        foreach (var ch in d.Name.ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        var s = sb.ToString().Trim('-');
        while (s.Contains("--", StringComparison.Ordinal)) s = s.Replace("--", "-", StringComparison.Ordinal);
        return d.Firmware == "tasmota" ? s.Replace('-', '_') : (s.Length == 0 ? "node" : s);
    }

    public static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.ToLowerInvariant()) sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '_');
        var s = sb.ToString().Trim('_');
        while (s.Contains("__", StringComparison.Ordinal)) s = s.Replace("__", "_", StringComparison.Ordinal);
        return s.Length == 0 ? "part" : s;
    }
}
