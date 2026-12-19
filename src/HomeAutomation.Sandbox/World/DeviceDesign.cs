using System.Globalization;
using System.Text;

namespace HomeAutomation.Sandbox.World;

/// <summary>
/// A design check result. <see cref="Code"/> is a stable id (e.g. supply.voltage, mains.meter-danger, wiring.pin) that
/// clients classify by, never the message text; <see cref="Category"/> groups codes: power, safety, wiring or info.
/// </summary>
public sealed record DesignIssue(string Level, string Message, string? PartId = null, string Code = "info.general")
{
    public string Category => CategoryOf(Code);

    public static string CategoryOf(string code) => code[..Math.Max(0, code.IndexOf('.'))] switch
    {
        "supply" or "rail" or "battery" or "strip" => "power",
        "mains" => "safety",
        "wiring" or "config" => "wiring",
        _ => "info",
    };

    /// <summary>Supply-side errors: the chosen supply (or its converters) can't run the design.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSupply => Code.StartsWith("supply.", StringComparison.Ordinal) || Code.StartsWith("battery.", StringComparison.Ordinal) || Code.StartsWith("rail.", StringComparison.Ordinal);
}

/// <summary>
/// An entity the finished firmware will expose, derived from a wired part. <see cref="ObjectId"/> is what ESPHome derives
/// from the entity name (and so what real hardware flashed with the generated YAML publishes); <see cref="Key"/> is the
/// sandbox's own stable key (part id, or part id + entity key) used for readings.
/// </summary>
public sealed record DesignedEntity(string ObjectId, string Name, PartConfig Part, PartSpec Spec, EntitySpec Entity)
{
    public string Key { get; init; } = ObjectId;
}

/// <summary>
/// Power budget. <see cref="PeakMa"/>/<see cref="IdleMa"/> are drawn from the supply at its own voltage (<see cref="SupplyVolts"/>),
/// with converted rails counted through their converters; <see cref="Rails"/> has each rail at its own voltage.
/// </summary>
public sealed record PowerBudget(int IdleMa, int PeakMa, int SupplyMa, string Summary)
{
    public double SupplyVolts { get; init; }
    public IReadOnlyList<RailPower> Rails { get; init; } = [];
    public SupplySuggestion? SuggestedSupply { get; init; }
}

/// <summary>Load on one rail at its own voltage.</summary>
public sealed record RailPower(string Id, string Label, double Volts, int PeakMa, int IdleMa, int CapacityMa, string Source);

/// <summary>A catalogue supply that runs the whole design at no more than 80 % of its rating (<see cref="Circuit.ContinuousDerating"/>), plus the converters it needs.</summary>
public sealed record SupplySuggestion(string Id, string Label, string Kind, double Volts, int Ma, int LoadMa, int HeadroomPct, IReadOnlyList<string> Converters, string Reason, bool IsCurrent);

/// <summary>Electrical and firmware rules for a board + parts design: pins, buses, power, firmware support.</summary>
public static class DeviceDesign
{
    public static string Domain(EntityKind k) => k switch
    {
        EntityKind.Light => "light",
        EntityKind.Switch => "switch",
        EntityKind.Binary => "binary_sensor",
        _ => "sensor",
    };

    private static List<DesignedEntity> RawEntities(DeviceConfig d)
    {
        var list = new List<DesignedEntity>();
        foreach (var p in d.Parts)
        {
            if (Catalog.Part(p.Part) is not { } spec) continue;
            foreach (var e in spec.Entities)
            {
                var single = spec.Entities.Count == 1;
                var key = single ? p.Id : $"{p.Id}_{e.Key}";
                var name = single || string.IsNullOrEmpty(e.Label) ? p.Name : $"{p.Name} {e.Label}";
                var objectId = EsphomeObjectId(name);
                list.Add(new DesignedEntity(objectId.Length == 0 ? key : objectId, name, p, spec, e) { Key = key });
            }
        }
        return list;
    }

    /// <summary>The entities, with object ids made unique per domain (ESPHome itself refuses duplicates; see <see cref="Validate"/>).</summary>
    public static IReadOnlyList<DesignedEntity> Entities(DeviceConfig d)
    {
        var seen = new HashSet<string>();
        var list = new List<DesignedEntity>();
        foreach (var e in RawEntities(d))
        {
            var domain = Domain(e.Entity.Kind);
            var id = e.ObjectId;
            for (var i = 2; !seen.Add(domain + "/" + id); i++) id = $"{e.ObjectId}_{i}";
            list.Add(id == e.ObjectId ? e : e with { ObjectId = id });
        }
        return list;
    }

    /// <summary>ESPHome's object id rule: snake_case the name (lowercase, spaces to _) then replace anything outside [a-z0-9_-] (per UTF-8 byte) with _.</summary>
    public static string EsphomeObjectId(string name)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            var c = (char)b;
            if (c is >= 'A' and <= 'Z') c = (char)(c + 32);
            sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' ? c : '_');
        }
        return sb.ToString();
    }

    /// <summary>A valid ESPHome component id: starts with a letter, then [a-z0-9_].</summary>
    public static string EsphomeId(string id)
    {
        var sb = new StringBuilder();
        foreach (var ch in id.ToLowerInvariant()) sb.Append(ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' ? ch : '_');
        var s = sb.ToString();
        return s.Length > 0 && char.IsAsciiLetterLower(s[0]) ? s : "id_" + s;
    }

    public static double Option(PartConfig p, PartSpec? spec, string key, double fallback = 0)
        => p.Options.TryGetValue(key, out var v) ? v : spec is not null && spec.DefaultOptions.TryGetValue(key, out var dv) ? dv : fallback;

    /// <summary>Pins without an internal pull-up: ESP32 GPIO34-39 (input only) and ESP8266 GPIO16.</summary>
    public static bool NoInternalPullup(BoardSpec board, string pinName)
    {
        var pin = board.Pin(pinName)?.Name;
        if (pin is null) return false;
        if (board.Family == "esp8266") return pin == "GPIO16";
        return board.Id == "esp32-devkit" && PinNumber(pin) is >= 34 and <= 39;
    }

    private static int PinNumber(string pin) => int.TryParse(pin.AsSpan(pin.StartsWith("GPIO", StringComparison.OrdinalIgnoreCase) ? 4 : 0), out var n) ? n : -1;

    public static PowerBudget Power(DeviceConfig d) => Power(d, Circuit.Plan(d));

    public static PowerBudget Power(DeviceConfig d, CircuitPlan plan)
    {
        var board = Catalog.Board(d.Board);
        double idle = board?.IdleMa ?? 100, peak = idle + 140; // Wi-Fi TX bursts
        foreach (var p in d.Parts)
        {
            if (Catalog.Part(p.Part) is not { } spec) continue;
            if (spec.Interface == PartInterface.LedStrip)
            {
                var leds = Circuit.StripLeds(p, spec);
                idle += leds * 1.0;
                peak += leds * Circuit.StripSpec(spec.Id).PixelA * 1000;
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
        var src = plan.Rails.FirstOrDefault(r => r.Id == "src");
        if (src is not null && board?.IsProduct != true)
        {
            var capMa = src.CapacityA * 1000;
            var rails = plan.Rails.Select(r => new RailPower(r.Id, r.Label, r.Volts, (int)Math.Round(r.PeakA * 1000), (int)Math.Round(r.IdleA * 1000), (int)Math.Round(r.CapacityA * 1000), r.Source)).ToList();
            var summary = src.PeakA * 1000 > capMa
                ? $"Peak {Circuit.Amps(src.PeakA)} from the {plan.Supply} is more than it can give ({Circuit.Amps(src.CapacityA)}): expect brownout resets at full brightness."
                : $"Peak {Circuit.Amps(src.PeakA)} of {Circuit.Amps(src.CapacityA)} from the {plan.Supply}.";
            var others = rails.Where(r => r.Id != "src" && r.PeakMa > 0 && Math.Abs(r.Volts - src.Volts) > 0.3).ToList();
            if (others.Count > 0)
                summary += " Per rail: " + string.Join(", ", others.Select(r => $"{r.Label} {Circuit.Amps(r.PeakMa / 1000.0)}")) + ".";
            // Peak and idle at the supply's own voltage: a 12 V strip is counted at 12 V, the ESP through its buck.
            return new PowerBudget((int)Math.Round(src.IdleA * 1000), (int)Math.Round(src.PeakA * 1000), d.SupplyMa, summary)
            {
                SupplyVolts = src.Volts,
                Rails = rails,
                SuggestedSupply = SuggestSupply(d, board!, plan),
            };
        }
        var productSummary = peak > d.SupplyMa
            ? $"Peak {Circuit.Amps(peak / 1000)} is more than the {Circuit.Amps(d.SupplyMa / 1000.0)} supply: expect brownout resets at full brightness."
            : $"Peak {Circuit.Amps(peak / 1000)} of {Circuit.Amps(d.SupplyMa / 1000.0)} available.";
        return new PowerBudget((int)idle, (int)peak, d.SupplyMa, productSummary) { SupplyVolts = d.SupplyVolts };
    }

    /// <summary>
    /// The smallest catalogue supply of the right voltage that runs every rail at no more than 80 % of its rating (the same continuous derating as the strip and rail checks) (12 V when a 12 V
    /// strip is fitted, with a buck for the board). Null for battery/mains builds that already work, or when nothing fits.
    /// </summary>
    public static SupplySuggestion? SuggestSupply(DeviceConfig d, BoardSpec board, CircuitPlan plan)
    {
        if (board.IsProduct) return null;
        var current = plan.Rails.FirstOrDefault(r => r.Id == "src");
        var currentOk = current is not null && current.PeakA / Circuit.ContinuousDerating <= current.CapacityA && !plan.Issues.Any(i => i.Level == "error" && IsSupplyIssue(i));
        if (d.SupplyKind is "battery" or "mains" && currentOk) return null;
        var needsVolts = d.Parts.Any(p => Catalog.Part(p.Part)?.Supply == "12V") ? 12.0 : 5.0;
        var candidates = Circuit.Supplies.Where(x => x.Kind is "usb" or "psu" && Math.Abs(x.Volts - needsVolts) < 0.2)
            .Where(x => board.Family != "rpi" || needsVolts > 5 || x.Id.StartsWith("pi-", StringComparison.Ordinal))
            .OrderBy(x => x.Ma);
        foreach (var c in candidates)
        {
            var trial = Clone(d, c);
            var tp = c.Kind == d.SupplyKind && Math.Abs(c.Volts - d.SupplyVolts) < 0.2 && c.Ma == d.SupplyMa ? plan : Circuit.Plan(trial);
            var src = tp.Rails.FirstOrDefault(r => r.Id == "src");
            if (src is null || src.PeakA / Circuit.ContinuousDerating > src.CapacityA) continue;
            if (tp.Issues.Any(i => i.Level == "error" && IsSupplyIssue(i))) continue;
            // Every converted rail needs the same headroom as the supply (the 80 % continuous derating the strip and rail checks use).
            if (tp.Rails.Any(r => r.FedFrom == "src" && r.CapacityA > 0 && r.PeakA / Circuit.ContinuousDerating > r.CapacityA)) continue;
            var converters = tp.Bom.Where(b => b.Category == "power" && b.Added && (b.Name.Contains("buck", StringComparison.OrdinalIgnoreCase) || b.Name.Contains("DC-DC", StringComparison.Ordinal)))
                .Select(b => $"{(b.Qty > 1 ? $"{b.Qty} x " : "")}{b.Name} ({b.Spec})").ToList();
            var headroom = (int)Math.Floor((src.CapacityA / Math.Max(0.001, src.PeakA) - 1) * 100);
            var reason = needsVolts > 5
                ? $"The 12 V strip sets the supply voltage; {Circuit.Amps(src.PeakA)} peak for every rail leaves {headroom}% headroom" + (converters.Count > 0 ? ", with a buck for the 5 V side." : ".")
                : $"{Circuit.Amps(src.PeakA)} peak for every rail leaves {headroom}% headroom.";
            return new SupplySuggestion(c.Id, c.Label, c.Kind, c.Volts, c.Ma, (int)Math.Round(src.PeakA * 1000), headroom, converters, reason,
                c.Kind == d.SupplyKind && Math.Abs(c.Volts - d.SupplyVolts) < 0.2 && c.Ma == d.SupplyMa);
        }
        return null;
    }

    /// <summary>Classified by code, so a part's own error (an HLW8012's mains danger, a pin clash) never vetoes a supply.</summary>
    private static bool IsSupplyIssue(DesignIssue i) => i.IsSupply;

    private static DeviceConfig Clone(DeviceConfig d, Circuit.SupplyOption s) => new()
    {
        Id = d.Id, Name = d.Name, RoomId = d.RoomId, Mac = d.Mac, Board = d.Board, Firmware = d.Firmware, Parts = d.Parts,
        SupplyKind = s.Kind, SupplyVolts = s.Volts, SupplyMa = s.Ma,
    };

    /// <summary>A DS18B20's 64-bit ROM address, stable per device and part: family 0x28, 48-bit serial, Dallas CRC-8 (ESPHome's byte order).</summary>
    public static ulong OneWireAddress(DeviceConfig d, PartConfig p)
    {
        var h = 14695981039346656037UL; // FNV-1a: stable across runs, unlike string.GetHashCode
        foreach (var ch in (d.Mac ?? "") + "/" + p.Id) { h ^= ch; h *= 1099511628211UL; }
        Span<byte> rom = stackalloc byte[7];
        rom[0] = 0x28;
        for (var i = 0; i < 6; i++) rom[i + 1] = (byte)(h >> (8 * i));
        byte crc = 0;
        foreach (var b in rom)
        {
            var inb = b;
            for (var i = 0; i < 8; i++)
            {
                var mix = (crc ^ inb) & 1;
                crc >>= 1;
                if (mix != 0) crc ^= 0x8C;
                inb >>= 1;
            }
        }
        ulong addr = 0;
        for (var i = 0; i < 7; i++) addr |= (ulong)rom[i] << (8 * i);
        return addr | ((ulong)crc << 56);
    }

    public static string OneWireHex(ulong address) => "0x" + address.ToString("x16", CultureInfo.InvariantCulture);

    public static IReadOnlyList<DesignIssue> Validate(DeviceConfig d) => Validate(d, Circuit.Plan(d));

    public static IReadOnlyList<DesignIssue> Validate(DeviceConfig d, CircuitPlan plan)
    {
        var issues = new List<DesignIssue>();
        var board = Catalog.Board(d.Board);
        if (board is null) return [new("error", $"Unknown board '{d.Board}'.", Code: "config.board")];
        if (!board.Firmwares.Contains(d.Firmware))
            issues.Add(new("error", $"{board.Name} can't run {FirmwareName(d.Firmware)}. Supported: {string.Join(", ", board.Firmwares.Select(FirmwareName))}.", Code: "config.firmware"));
        if (board.IsProduct)
        {
            issues.AddRange(plan.Issues);
            return issues;
        }

        var used = new Dictionary<string, List<(PartConfig Part, PartSpec Spec, string Role)>>(StringComparer.OrdinalIgnoreCase);
        var i2cAddresses = new Dictionary<int, PartConfig>();
        (string? Sda, string? Scl) i2cBus = (null, null);
        var ids = new HashSet<string>();

        foreach (var p in d.Parts)
        {
            if (!ids.Add(p.Id)) issues.Add(new("error", $"Two parts share the id '{p.Id}'.", p.Id, Code: "config.part-id"));
            if (Catalog.Part(p.Part) is not { } spec) { issues.Add(new("error", $"Unknown part '{p.Part}'.", p.Id, Code: "config.part")); continue; }
            if (spec.Families is { } fam && !fam.Contains(board.Family))
                issues.Add(new("error", $"{spec.Name} isn't supported on {board.Name}.", p.Id, Code: "config.part-family"));

            foreach (var role in spec.PinRoles)
            {
                if (!p.Pins.TryGetValue(role, out var pinName) || string.IsNullOrWhiteSpace(pinName))
                {
                    issues.Add(new("error", $"{p.Name}: wire the '{role}' pin.", p.Id, Code: "wiring.unwired"));
                    continue;
                }
                var pin = board.Pin(pinName);
                if (pin is null) { issues.Add(new("error", $"{p.Name}: {board.Name} has no {pinName}.", p.Id, Code: "wiring.pin")); continue; }
                if (!used.TryGetValue(pin.Name, out var users)) used[pin.Name] = users = [];
                users.Add((p, spec, role));

                if (pin.Has(PinFlags.Flash)) issues.Add(new("error", $"{p.Name}: {pin.Name} is {pin.Note}. Using it crashes the board.", p.Id, Code: "wiring.flash-pin"));
                var isOutput = spec.OutputRoles.Contains(role);
                if (isOutput && !pin.Has(PinFlags.Output)) issues.Add(new("error", $"{p.Name}: {pin.Name} is input only and can't drive '{role}'.", p.Id, Code: "wiring.input-only"));
                if (spec.Interface == PartInterface.Adc)
                {
                    if (board.Family == "rpi") issues.Add(new("error", $"{p.Name}: Raspberry Pis have no analog inputs. Add an ADS1115 I2C ADC.", p.Id, Code: "wiring.adc"));
                    else if (pin.Has(PinFlags.Adc2)) issues.Add(new("error", $"{p.Name}: {pin.Name} is on ADC2, which can't be read while Wi-Fi is on. Pick an ADC1 pin.", p.Id, Code: "wiring.adc"));
                    else if (!pin.Has(PinFlags.Adc1)) issues.Add(new("error", $"{p.Name}: {pin.Name} has no ADC. Pick an analog pin.", p.Id, Code: "wiring.adc"));
                }
                if (spec.Interface == PartInterface.I2c)
                {
                    if (role == "sda") i2cBus.Sda ??= pin.Name;
                    if (role == "scl") i2cBus.Scl ??= pin.Name;
                    if ((role == "sda" && !string.Equals(i2cBus.Sda, pin.Name, StringComparison.OrdinalIgnoreCase))
                        || (role == "scl" && !string.Equals(i2cBus.Scl, pin.Name, StringComparison.OrdinalIgnoreCase)))
                        issues.Add(new("warning", $"{p.Name}: put all I2C parts on one bus ({i2cBus.Sda}/{i2cBus.Scl}).", p.Id, Code: "wiring.i2c-bus"));
                }
                var boot = BootStrapIssue(board, pin.Name, p, spec, role);
                if (boot is not null) issues.Add(boot);
                else if (pin.Has(PinFlags.Strapping))
                    issues.Add(new(pin.Name == "GPIO12" && board.Id == "esp32-devkit" ? "error" : "warning", $"{p.Name}: {pin.Name} is a {pin.Note}.", p.Id, Code: "wiring.strapping"));
                if (pin.Has(PinFlags.Usb)) issues.Add(new("warning", $"{p.Name}: {pin.Name} is {pin.Note}; you lose USB flashing and logs.", p.Id, Code: "wiring.usb-pin"));
                if (pin.Has(PinFlags.Uart0))
                {
                    // The logger only uses UART0 TX; RX is driven by the board's USB-serial chip while the cable is plugged in.
                    if (IsUart0Tx(board, pin.Name))
                        issues.Add(new("warning", $"{p.Name}: {pin.Name} is {pin.Note}; set logger baud_rate: 0 so the log doesn't drive it.", p.Id, Code: "wiring.uart0"));
                    else
                        issues.Add(new("warning", $"{p.Name}: {pin.Name} is {pin.Note}; the board's USB-serial chip drives it while the USB cable is connected, so unplug USB (power it from 5V) when using this pin.", p.Id, Code: "wiring.uart0"));
                }
                if (pin.Has(PinFlags.OnboardLed)) issues.Add(new("info", $"{p.Name}: {pin.Name} also drives the board's on-board LED ({pin.Note}).", p.Id, Code: "info.onboard-led"));
                var pulledUpInput = spec.Id is "reed" or "button";
                if (pulledUpInput && NoInternalPullup(board, pin.Name))
                    issues.Add(new("warning", $"{p.Name}: {pin.Name} has no internal pull-up; add a 10 k resistor to 3.3 V (the plan and BOM include it).", p.Id, Code: "wiring.pullup"));

                // Classic ESP32 pins that toggle or carry PWM/UART output during boot.
                if (board.Id == "esp32-devkit" && spec.Interface == PartInterface.Relay && PinNumber(pin.Name) is 1 or 3 or 5 or 14 or 15)
                    issues.Add(new("warning", $"{p.Name}: {pin.Name} toggles during boot, so the relay clicks on briefly at every reset. Use a pin such as GPIO16-19, 21-23, 25-27 or 32-33.", p.Id, Code: "wiring.boot-toggle"));
                if (spec.Interface == PartInterface.LedStrip && board.Family == "esp8266" && pin.Name is not ("GPIO2" or "GPIO3"))
                    issues.Add(new("warning", $"{p.Name}: on {pin.Name} the ESP8266 can only bit-bang the strip, which works but flickers when Wi-Fi is busy. GPIO2 (UART1 method) or GPIO3 (DMA method) give glitch-free timing.", p.Id, Code: "wiring.strip-pin"));
            }

            if (spec.I2cAddress is { } addr)
            {
                if (i2cAddresses.TryGetValue(addr, out var other))
                    issues.Add(new("error", $"{p.Name} and {other.Name} both use I2C address 0x{addr:X2}.", p.Id, Code: "wiring.i2c-address"));
                else i2cAddresses[addr] = p;
            }

            if (spec.Interface == PartInterface.LedStrip)
            {
                if (board.Family == "rpi" && p.Pins.GetValueOrDefault("data") is { } dp && !dp.Equals("GPIO18", StringComparison.OrdinalIgnoreCase))
                    issues.Add(new("error", $"{p.Name}: on a Raspberry Pi the WS281x driver needs GPIO18 (PWM).", p.Id, Code: "wiring.strip-pin"));
                if (!board.Is5VTolerant)
                    issues.Add(new("info", $"{p.Name}: 3.3 V data is below the strip's 3.5 V threshold, so the plan includes a 74AHCT125 level shifter (one chip serves up to four strips).", p.Id, Code: "info.level-shifter"));
                if (spec.Id == "ws2815")
                    issues.Add(new("info", $"{p.Name}: tie the first pixel's BI (backup data in) to GND; leaving it floating makes the first pixels flicker.", p.Id, Code: "info.ws2815-bi"));
            }
            // The power meter has its own (non-isolated, mains-referenced) supply advice.
            if (spec.Supply == "5V" && board.Family != "rpi" && spec.Interface != PartInterface.PowerMeter)
                issues.Add(new("info", $"{p.Name}: needs 5 V; take it from the 5V/VIN pin, not 3V3.", p.Id, Code: "info.5v-part"));
            if (spec.Interface == PartInterface.PowerMeter && !board.Is5VTolerant)
                issues.Add(new("info", $"{p.Name}: CF and CF1 are 5 V outputs; the plan adds a 10 k / 20 k divider on each so the {board.Name} sees 3.3 V.", p.Id, Code: "info.cf-divider"));
            if (spec.Interface == PartInterface.PowerMeter && !d.Parts.Any(x => Catalog.Part(x.Part)?.Interface == PartInterface.Relay))
                issues.Add(new("warning", $"{p.Name}: there is no relay on this device to measure.", p.Id, Code: "info.meter-no-relay"));
            if (spec.Id == "ld2410" && board.Id == "esp8266-d1mini")
            {
                var tx = p.Pins.GetValueOrDefault("tx");
                var rx = p.Pins.GetValueOrDefault("rx");
                var uart0 = string.Equals(tx, "GPIO1", StringComparison.OrdinalIgnoreCase) && string.Equals(rx, "GPIO3", StringComparison.OrdinalIgnoreCase);
                var swapped = string.Equals(tx, "GPIO15", StringComparison.OrdinalIgnoreCase) && string.Equals(rx, "GPIO13", StringComparison.OrdinalIgnoreCase);
                if (!uart0 && !swapped)
                    issues.Add(new("warning", $"{p.Name}: 256000 baud on the ESP8266's software UART is unreliable. Use hardware UART0: TX GPIO1 / RX GPIO3 with logger baud_rate: 0 (unplug USB, its serial chip drives GPIO3), or the swapped UART0 pins TX GPIO15 / RX GPIO13 (never put the radar's TX on GPIO15: it idles high and the board won't boot).", p.Id, Code: "wiring.uart"));
                else if (swapped)
                    issues.Add(new("info", $"{p.Name}: swapped UART0 (TX GPIO15, RX GPIO13): keep the board's 10 k pull-down on GPIO15 so it is low at reset.", p.Id, Code: "info.uart-swap"));
            }
        }

        foreach (var (pin, users) in used)
        {
            if (users.Count < 2) continue;
            var allI2c = users.All(u => u.Spec.Interface == PartInterface.I2c);
            var allOneWire = users.All(u => u.Spec.Interface == PartInterface.OneWire);
            if (!allI2c && !allOneWire)
                issues.Add(new("error", $"{pin} is wired to {string.Join(" and ", users.Select(u => $"{u.Part.Name} ({u.Role})").Distinct())}.", users[0].Part.Id, Code: "wiring.pin-conflict"));
        }

        if (d.Firmware == "esphome")
            foreach (var dup in RawEntities(d).GroupBy(e => (Domain(e.Entity.Kind), e.ObjectId)).Where(g => g.Count() > 1))
                issues.Add(new("error", $"{string.Join(" and ", dup.Select(e => $"'{e.Name}'").Distinct())} would all get the ESPHome object id '{dup.Key.ObjectId}'; ESPHome won't compile that. Rename one.", dup.First().Part.Id, Code: "config.object-id"));

        issues.AddRange(plan.Issues);
        if (d.Firmware == "esphome" && !d.Parts.Any(p => Catalog.Part(p.Part)?.Entities.Count > 0))
            issues.Add(new("info", "This device has no entities yet; the hub will see nothing to control.", Code: "info.no-entities"));
        return issues;
    }

    /// <summary>
    /// Boot-strapping rules: ESP8266 GPIO15 must be low at reset; ESP8266 GPIO0/GPIO2, ESP32/ESP32-S3 GPIO0 and ESP32-C6 GPIO9 must be high.
    /// Parts that hold the pin in the wrong state are errors; ones that only might (a PIR that sees motion, a pressed button) warnings.
    /// </summary>
    private static DesignIssue? BootStrapIssue(BoardSpec board, string pin, PartConfig p, PartSpec spec, string role)
    {
        if (board.Family == "esp8266" && pin == "GPIO15")
        {
            if (spec.Id is "reed" or "button" or "dht22" or "ds18b20")
                return new("error", $"{p.Name}: GPIO15 must be low at boot (10 k pull-down on the board). A pulled-up input or a button to GND holds it in the wrong state and the board won't boot. Use another pin.", p.Id, Code: "wiring.boot-strap");
            if (spec.Interface == PartInterface.Relay)
                return new("error", $"{p.Name}: active-low relay modules pull their input high, which holds GPIO15 high at boot and stops the ESP8266 booting. Use another pin.", p.Id, Code: "wiring.boot-strap");
            if (spec.Interface == PartInterface.I2c)
                return new("error", $"{p.Name}: the I2C pull-ups hold GPIO15 high at reset, so the ESP8266 won't boot. Use another pin.", p.Id, Code: "wiring.boot-strap");
            if (spec.Interface == PartInterface.Uart && role == "rx")
                return new("error", $"{p.Name}: the radar's TX idles high, which holds GPIO15 high at reset and stops the ESP8266 booting. Use GPIO15 only for the ESP's TX (swapped UART0).", p.Id, Code: "wiring.boot-strap");
            if (spec.Id is "hc-sr501" or "am312")
                return new("warning", $"{p.Name}: GPIO15 must be low at reset; a PIR that sees motion while the board powers up holds it high and it won't boot.", p.Id, Code: "wiring.boot-strap");
            return null;
        }
        // Boot-mode pins that must read high at reset: ESP8266 GPIO0/2, ESP32 and ESP32-S3 GPIO0, ESP32-C6 GPIO9.
        var mustBeHigh = (board.Family == "esp8266" && pin is "GPIO0" or "GPIO2") || (board.Id is "esp32-devkit" or "esp32-s3" && pin == "GPIO0")
                         || (board.Id == "esp32-c6" && pin == "GPIO9");
        if (!mustBeHigh) return null;
        if (spec.Id == "reed")
            return new("error", $"{p.Name}: {pin} must be high at reset; a closed reed switch pulls it to GND and the board boots into flash mode (or not at all). Use another pin.", p.Id, Code: "wiring.boot-strap");
        if (spec.Id is "hc-sr501" or "am312")
            return new("error", $"{p.Name}: {pin} must be high at reset, but the PIR's output idles low, so the board won't boot normally. Use another pin.", p.Id, Code: "wiring.boot-strap");
        if (spec.Id == "button")
            return new("warning", $"{p.Name}: {pin} must be high at reset; holding the button while powering up boots into flash mode.", p.Id, Code: "wiring.boot-strap");
        return null;
    }

    /// <summary>The UART0 TX pin (the one the logger drives).</summary>
    private static bool IsUart0Tx(BoardSpec board, string pin) => board.Id switch
    {
        "esp32-s3" => pin == "GPIO43",
        "esp32-c6" => pin == "GPIO16",
        _ => pin == "GPIO1",
    };

    public static string FirmwareName(string fw) => fw switch
    {
        "esphome" => "ESPHome",
        "tasmota" => "Tasmota",
        "pi-agent" => "HAS Pi agent",
        _ => fw,
    };

    /// <summary>A YAML double-quoted scalar.</summary>
    private static string Q(string s) => "\"" + OneLine(s).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ');

    private static string Num(double v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>The config to flash: ESPHome YAML, Tasmota console commands or the Pi agent's config.</summary>
    public static string FirmwareConfig(DeviceConfig d, NetworkConfig net, string? area = null)
    {
        var board = Catalog.Board(d.Board);
        var node = NodeName(d);
        var sb = new StringBuilder();
        if (d.Firmware == "tasmota")
        {
            sb.AppendLine($"# Tasmota console commands for {OneLine(d.Name)} ({board?.Name})");
            sb.AppendLine("# Flash Tasmota, join its tasmota-XXXX hotspot, set Wi-Fi, then paste into Console:");
            sb.AppendLine($"Backlog SSID1 {OneLine(net.Ssid)}; Password1 <wifi password>; MqttHost <hub IP>; MqttPort 1883; Topic {node}; DeviceName {OneLine(d.Name)}; FriendlyName1 {OneLine(d.Name)}; SetOption19 0; TelePeriod 10");
            return sb.ToString();
        }
        if (d.Firmware == "pi-agent")
        {
            sb.AppendLine($"# /etc/has-agent/config.yaml for {OneLine(d.Name)} ({board?.Name})");
            sb.AppendLine($"node: {node}");
            sb.AppendLine("mqtt:\n  broker: <hub IP>\n  port: 1883\n  discovery_prefix: homeassistant");
            sb.AppendLine("entities:");
            foreach (var p in d.Parts)
            {
                var spec = Catalog.Part(p.Part);
                sb.AppendLine($"  - id: {EsphomeId(p.Id)}\n    part: {p.Part}\n    name: {Q(p.Name)}");
                foreach (var (role, pin) in p.Pins) sb.AppendLine($"    {role}: {Q(pin)}");
                if (spec?.I2cAddress is { } a) sb.AppendLine($"    address: 0x{a:X2}");
            }
            return sb.ToString();
        }

        var family = board?.Family ?? "esp32";
        var entityNames = Entities(d).ToDictionary(e => e.Key, e => e.Name);
        string Name(PartConfig p, string? key = null) => Q(entityNames.GetValueOrDefault(key is null ? p.Id : $"{p.Id}_{key}") ?? p.Name);
        string Pin(PartConfig p, string role) => OneLine(p.Pins.GetValueOrDefault(role) ?? "");

        sb.AppendLine($"# ESPHome config generated by the HAS sandbox for {OneLine(d.Name)}.");
        sb.AppendLine("# Flash with: esphome run " + node + ".yaml");
        sb.AppendLine("# Entity names below give the same MQTT object ids the sandbox device published, so the hub sees the same entities.");
        sb.AppendLine("esphome:");
        sb.AppendLine($"  name: {node}");
        sb.AppendLine($"  friendly_name: {Q(d.Name)}");
        // Published as the discovery device's suggested_area, so the hub can put it in the right room on first discovery.
        if (!string.IsNullOrWhiteSpace(area)) sb.AppendLine($"  area: {Q(area)}");
        sb.AppendLine();
        if (family == "esp8266")
            sb.AppendLine($"esp8266:\n  board: {board?.PlatformBoard}");
        else
            sb.AppendLine($"esp32:\n  board: {board?.PlatformBoard}\n  framework:\n    type: esp-idf");
        sb.AppendLine();
        sb.AppendLine("logger:\n");
        // api: + ota: match the _esphomelib._tcp mDNS service the board announces (port 6053).
        sb.AppendLine("api:\n  encryption:\n    key: !secret api_encryption_key   # 32-byte base64 key, e.g. from `esphome wizard` or the ESPHome dashboard\n");
        sb.AppendLine("ota:\n  - platform: esphome\n    password: !secret ota_password\n");
        sb.AppendLine("wifi:\n  ssid: !secret wifi_ssid\n  password: !secret wifi_password\n  ap: {}\n\ncaptive_portal:\nimprov_serial:");
        if (board?.HasBle == true) sb.AppendLine("esp32_improv:\n  authorizer: none");
        sb.AppendLine();
        sb.AppendLine("mqtt:\n  broker: !secret mqtt_broker\n  discovery: true\n  discovery_retain: true\n  topic_prefix: " + node);
        sb.AppendLine();

        var parts = d.Parts.Select(p => (Part: p, Spec: Catalog.Part(p.Part))).Where(x => x.Spec is not null).Select(x => (x.Part, Spec: x.Spec!)).ToList();
        var i2c = parts.FirstOrDefault(x => x.Spec.Interface == PartInterface.I2c);
        if (i2c.Part is not null)
            sb.AppendLine($"i2c:\n  sda: {Pin(i2c.Part, "sda")}\n  scl: {Pin(i2c.Part, "scl")}\n  scan: true\n");
        var oneWire = parts.Where(x => x.Spec.Interface == PartInterface.OneWire).GroupBy(x => Pin(x.Part, "data")).ToList();
        if (oneWire.Count > 0)
        {
            sb.AppendLine("one_wire:");
            foreach (var bus in oneWire) sb.AppendLine($"  - platform: gpio\n    pin: {bus.Key}\n    id: {EsphomeId("ow_" + bus.Key)}");
            sb.AppendLine();
        }
        var uart = parts.FirstOrDefault(x => x.Spec.Interface == PartInterface.Uart);
        if (uart.Part is not null)
            sb.AppendLine($"uart:\n  tx_pin: {Pin(uart.Part, "tx")}\n  rx_pin: {Pin(uart.Part, "rx")}\n  baud_rate: 256000\n  parity: NONE\n  stop_bits: 1\n\nld2410:\n");

        string InputPin(PartConfig p, string role, bool inverted)
        {
            var pin = Pin(p, role);
            var noPullup = board is not null && NoInternalPullup(board, pin);
            return $"    pin:\n      number: {pin}\n      mode: {(noPullup ? "INPUT   # no internal pull-up on " + pin + ": fit a 10 k resistor to 3.3 V" : "INPUT_PULLUP")}" + (inverted ? "\n      inverted: true" : "");
        }

        var sensors = new StringBuilder();
        var binaries = new StringBuilder();
        var lights = new StringBuilder();
        var switches = new StringBuilder();
        var firstOutput = parts.FirstOrDefault(x => x.Spec.Interface is PartInterface.LedStrip or PartInterface.Relay).Part?.Id;
        foreach (var (p, spec) in parts)
        {
            var interval = Num(Math.Clamp(Option(p, spec, "interval", 10), 1, 86400));
            switch (spec.Id)
            {
                case "dht22":
                    sensors.AppendLine($"  - platform: dht\n    model: AM2302\n    pin: {Pin(p, "data")}\n    temperature:\n      name: {Name(p, "temperature")}\n    humidity:\n      name: {Name(p, "humidity")}\n    update_interval: {interval}s");
                    break;
                case "sht40":
                    sensors.AppendLine($"  - platform: sht4x\n    temperature:\n      name: {Name(p, "temperature")}\n    humidity:\n      name: {Name(p, "humidity")}\n    update_interval: {interval}s");
                    break;
                case "bme280":
                    sensors.AppendLine($"  - platform: bme280_i2c\n    address: 0x76\n    temperature:\n      name: {Name(p, "temperature")}\n    humidity:\n      name: {Name(p, "humidity")}\n    pressure:\n      name: {Name(p, "pressure")}\n    update_interval: {interval}s");
                    break;
                case "ds18b20":
                    var bus = oneWire.First(g => g.Key == Pin(p, "data"));
                    sensors.Append($"  - platform: dallas_temp\n    name: {Name(p)}\n");
                    if (oneWire.Count > 1) sensors.Append($"    one_wire_id: {EsphomeId("ow_" + bus.Key)}\n");
                    if (bus.Count() > 1)
                        sensors.Append($"    # Several sensors share this bus. This is the simulated probe's address from the boot log (one_wire scan);\n    # a real probe has its own: copy it from your board's boot log.\n    address: {OneWireHex(OneWireAddress(d, p))}\n");
                    sensors.AppendLine($"    resolution: 12\n    update_interval: {interval}s");
                    break;
                case "bh1750":
                    sensors.AppendLine($"  - platform: bh1750\n    name: {Name(p)}\n    address: 0x23\n    update_interval: {interval}s");
                    break;
                case "soil":
                    var adc = family == "esp8266"
                        ? "    filters:\n      - multiply: 3.2   # D1 mini A0 divider: the ADC reads 0-1 V for 0-3.2 V at the pin\n"
                        : "    attenuation: 12db\n    filters:\n";
                    sensors.AppendLine($"  - platform: adc\n    pin: {Pin(p, "aout")}\n    name: {Name(p)}\n    unit_of_measurement: \"%\"\n{adc}      - calibrate_linear:\n          - 2.80 -> 0.0   # dry, in air\n          - 1.20 -> 100.0 # in water\n    update_interval: {interval}s");
                    break;
                case "wifi-signal":
                    sensors.AppendLine($"  - platform: wifi_signal\n    name: {Name(p)}\n    update_interval: 60s");
                    break;
                case "uptime":
                    sensors.AppendLine($"  - platform: uptime\n    name: {Name(p)}");
                    break;
                case "hlw8012":
                    var relay = parts.FirstOrDefault(x => x.Spec.Interface == PartInterface.Relay).Part;
                    sensors.AppendLine($"  - platform: hlw8012\n    sel_pin:\n      number: {Pin(p, "sel")}\n      inverted: true\n    cf_pin: {Pin(p, "cf")}\n    cf1_pin: {Pin(p, "cf1")}\n    power:\n      name: {Name(p, "power")}\n    voltage:\n      name: {Name(p, "voltage")}\n    current:\n      name: {Name(p, "current")}\n    energy:\n      name: {Name(p, "energy")}\n    update_interval: {interval}s   # measures {OneLine(relay?.Name ?? "the relay")}");
                    break;
                case "hc-sr501":
                case "am312":
                    binaries.AppendLine($"  - platform: gpio\n    pin: {Pin(p, "out")}\n    name: {Name(p)}\n    device_class: motion");
                    break;
                case "ld2410":
                    binaries.AppendLine($"  - platform: ld2410\n    has_target:\n      name: {Name(p)}");
                    break;
                case "reed":
                    binaries.AppendLine($"  - platform: gpio\n{InputPin(p, "in", false)}\n    name: {Name(p)}\n    device_class: door");
                    break;
                case "button":
                    var toggles = firstOutput is null ? null : $"{(parts.Any(x => x.Part.Id == firstOutput && x.Spec.Interface == PartInterface.LedStrip) ? "light" : "switch")}.toggle: {EsphomeId(firstOutput)}";
                    binaries.AppendLine($"  - platform: gpio\n{InputPin(p, "in", true)}\n    name: {Name(p)}\n    internal: true" + (toggles is null ? "   # nothing to toggle yet" : $"\n    on_press:\n      - {toggles}"));
                    break;
                case "ws2812b":
                case "ws2815":
                    var dataPin = Pin(p, "data");
                    string platform;
                    if (family == "esp8266")
                    {
                        var method = dataPin.Equals("GPIO2", StringComparison.OrdinalIgnoreCase) ? "\n    method:\n      type: esp8266_uart\n      bus: 1"
                            : dataPin.Equals("GPIO3", StringComparison.OrdinalIgnoreCase) ? "\n    method:\n      type: esp8266_dma"
                            : "\n    method:\n      type: bit_bang   # works on any pin but flickers with Wi-Fi busy; GPIO2 (UART1) or GPIO3 (DMA) are glitch-free";
                        platform = $"neopixelbus\n    type: GRB\n    variant: {(spec.Id == "ws2815" ? "WS2813   # WS2815 timing" : "WS2812")}{method}";
                    }
                    else platform = "esp32_rmt_led_strip\n    chipset: WS2812\n    rgb_order: GRB";
                    lights.AppendLine($"  - platform: {platform}\n    id: {EsphomeId(p.Id)}\n    name: {Name(p)}\n    pin: {dataPin}\n    num_leds: {Num(Circuit.StripLeds(p, spec))}\n    restore_mode: RESTORE_DEFAULT_OFF\n    effects:\n      - addressable_rainbow:\n          name: Rainbow\n      - addressable_color_wipe:\n          name: Color Wipe\n      - addressable_twinkle:\n          name: Twinkle");
                    break;
                case "relay":
                    switches.AppendLine($"  - platform: gpio\n    id: {EsphomeId(p.Id)}\n    name: {Name(p)}\n    pin:\n      number: {Pin(p, "in")}\n      inverted: true\n    restore_mode: RESTORE_DEFAULT_OFF   # drives: {OneLine(p.Drives ?? "appliance")}, {Num(Option(p, spec, "loadWatts", 60))} W");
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
        // A name with no letters or digits still needs a usable node name / topic.
        if (s.Length == 0) return $"device-{(d.Mac.Length >= 4 ? d.Mac[^4..].ToLowerInvariant() : "0000")}";
        return d.Firmware == "tasmota" ? s.Replace('-', '_') : s;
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
