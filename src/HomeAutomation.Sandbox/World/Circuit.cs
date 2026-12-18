using System.Globalization;

namespace HomeAutomation.Sandbox.World;

/// <summary>A supply rail in the design (12 V from the PSU, 5 V from a buck converter, 3.3 V from the board's LDO...).</summary>
public sealed record Rail(string Id, string Label, double Volts, string Source, string SourceRef, double CapacityA, double PeakA, double IdleA, IReadOnlyList<string> Loads, string? FedFrom);

/// <summary>One line of the bill of materials, including parts the planner added and why.</summary>
public sealed record BomItem(string Ref, string Category, string Name, string Spec, int Qty, string Why, bool Added);

/// <summary>How an LED strip is powered and driven.</summary>
public sealed record StripPlan(
    string PartId, string Name, string Chip, double Volts, int Leds, double LengthM, double PeakA,
    double DropUnfedV, int Feeds, int RecommendedFeeds, double EndVolts, double MinVolts, IReadOnlyList<double> FeedAtM,
    string FeedWire, double FeedWireDropV, string Fuse, int Psus, double? BrightnessCapPct, string Data, string DataFix);

public sealed record SchematicRail(string Id, string Label, double Volts, string Color);
public sealed record SchematicPin(string Name, string Net, string Kind); // kind: power, gnd, signal, out
public sealed record SchematicBlock(string Ref, string Title, string Subtitle, string Kind, int Column, IReadOnlyList<SchematicPin> Pins, string? Part = null);
public sealed record SchematicInline(string Kind, string Label);
public sealed record SchematicLink(string FromRef, string FromPin, string ToRef, string ToPin, string Net, string Kind, IReadOnlyList<SchematicInline> Inline, string? Note = null);
public sealed record Schematic(IReadOnlyList<SchematicRail> Rails, IReadOnlyList<SchematicBlock> Blocks, IReadOnlyList<SchematicLink> Links);

public sealed record CircuitPlan(string Supply, IReadOnlyList<Rail> Rails, IReadOnlyList<BomItem> Bom, IReadOnlyList<StripPlan> Strips, IReadOnlyList<DesignIssue> Issues, Schematic Schematic, string? Runtime);

/// <summary>Live electrical state for a device (from its current light levels and relays).</summary>
public sealed record CircuitLive(IReadOnlyDictionary<string, double> RailLoadA, IReadOnlyDictionary<string, double> StripEndVolts, string? Overload);

/// <summary>
/// Plans how a device is powered and wired: supply, step-down converters, LDOs, rails, LED-strip power injection,
/// wire gauges, fuses, pull-ups and level shifters, and draws the resulting schematic.
/// </summary>
public static class Circuit
{
    // ------------------------------------------------------------ reference data

    public sealed record SupplyOption(string Id, string Kind, double Volts, int Ma, string Label);

    /// <summary>Supplies the builder offers (Mean Well LRS series for DC, HLK for in-wall mains, 18650 cell).</summary>
    public static readonly IReadOnlyList<SupplyOption> Supplies =
    [
        new("usb-0.5", "usb", 5, 500, "Laptop USB port, 5 V 0.5 A"),
        new("usb-1", "usb", 5, 1000, "USB charger, 5 V 1 A"),
        new("usb-2", "usb", 5, 2000, "USB charger, 5 V 2 A"),
        new("usb-3", "usb", 5, 3000, "USB-C charger, 5 V 3 A"),
        new("pi-2.5", "usb", 5.1, 2500, "Raspberry Pi supply, 5.1 V 2.5 A"),
        new("pi-3", "usb", 5.1, 3000, "Raspberry Pi USB-C supply, 5.1 V 3 A"),
        new("psu5-7", "psu", 5, 7000, "Mean Well LRS-35-5, 5 V 7 A"),
        new("psu5-10", "psu", 5, 10000, "Mean Well LRS-50-5, 5 V 10 A"),
        new("psu5-18", "psu", 5, 18000, "Mean Well LRS-100-5, 5 V 18 A"),
        new("psu5-40", "psu", 5, 40000, "Mean Well LRS-200-5, 5 V 40 A"),
        new("psu12-2", "psu", 12, 2000, "12 V 2 A adapter"),
        new("psu12-4", "psu", 12, 4200, "Mean Well LRS-50-12, 12 V 4.2 A"),
        new("psu12-8", "psu", 12, 8500, "Mean Well LRS-100-12, 12 V 8.5 A"),
        new("psu12-12", "psu", 12, 12500, "Mean Well LRS-150-12, 12 V 12.5 A"),
        new("psu12-29", "psu", 12, 29000, "Mean Well LRS-350-12, 12 V 29 A"),
        new("psu24-4", "psu", 24, 4500, "Mean Well LRS-100-24, 24 V 4.5 A"),
        new("psu24-14", "psu", 24, 14600, "Mean Well LRS-350-24, 24 V 14.6 A"),
        new("mains", "mains", 230, 600, "Mains 230 V via HLK-PM01 module (5 V 0.6 A)"),
        new("battery", "battery", 3.7, 3000, "18650 Li-ion cell, 3000 mAh"),
    ];

    private static readonly (int Awg, double MaxA, double OhmPerM)[] Wires =
    [
        (26, 0.5, 0.134), (24, 1, 0.084), (22, 2, 0.053), (20, 3, 0.033), (18, 5, 0.021), (16, 8, 0.013), (14, 12, 0.0083), (12, 18, 0.0052),
    ];

    private static readonly double[] FuseSizes = [0.5, 1, 2, 3, 5, 7.5, 10, 15, 20, 25, 30];

    private static (string Name, double MaxA) Buck(double loadA, double vin) => loadA switch
    {
        <= 2.4 when vin <= 24 => ("MP1584EN buck module", 3),
        <= 2.4 => ("LM2596HV buck module", 3),
        <= 4 => ("XL4015 buck module", 5),
        <= 6.4 => ("XL4016 buck module", 8),
        _ => ("Mean Well DDR-120B (DIN-rail DC-DC)", 10),
    };

    /// <summary>Full-white current per pixel and loop resistance of the strip's copper per metre.</summary>
    private static (double PixelA, double OhmPerM, double MaxDropV, string Chip) StripSpec(string part) => part == "ws2815"
        ? (0.025, 0.06, 1.2, "WS2815")
        : (0.06, 0.06, 0.3, "WS2812B");

    private static string F(double v, string fmt = "0.0") => v.ToString(fmt, CultureInfo.InvariantCulture);

    // ------------------------------------------------------------ planning

    public static CircuitPlan Plan(DeviceConfig d)
    {
        var board = Catalog.Board(d.Board) ?? Catalog.Boards[0];
        var issues = new List<DesignIssue>();
        var bom = new List<BomItem>();
        var rails = new List<Rail>();
        var strips = new List<StripPlan>();
        var blocks = new List<SchematicBlock>();
        var links = new List<SchematicLink>();
        var srails = new List<SchematicRail>();
        string? runtime = null;

        if (board.IsProduct)
        {
            var internalRail = new Rail("3v3", "3.3 V", 3.3, "Built-in AC-DC", "U1", 0.3, 0.12, 0.07, [board.Name], "mains");
            bom.Add(new BomItem("U1", "device", board.Name, "Mains 230 V in, relay out", 1, "Finished product with its own AC-DC supply.", false));
            srails.Add(new SchematicRail("mains", "230 V AC", 230, "#ff8a5c"));
            blocks.Add(new SchematicBlock("U1", board.Name, "Tasmota", "mcu", 1, [new("L", "mains", "power"), new("N", "gnd", "gnd")]));
            foreach (var p in d.Parts)
            {
                var load = DeviceDesign.Option(p, Catalog.Part(p.Part) ?? Catalog.Parts[0], "loadWatts", 60);
                blocks.Add(new SchematicBlock(p.Id.ToUpperInvariant(), p.Name, $"{p.Drives ?? "load"}, {F(load, "0")} W", "load", 2, [new("L", "switched", "signal")], p.Part));
                links.Add(new SchematicLink("U1", "L out", p.Id.ToUpperInvariant(), "L", "switched", "power", []));
            }
            return new CircuitPlan("Mains 230 V (built in)", [internalRail], bom, [], [], new Schematic(srails, blocks, links), null);
        }

        var supply = Supplies.FirstOrDefault(s => s.Kind == d.SupplyKind && Math.Abs(s.Volts - d.SupplyVolts) < 0.2 && s.Ma == d.SupplyMa)
                     ?? new SupplyOption("custom", d.SupplyKind, d.SupplyVolts, d.SupplyMa, $"{F(d.SupplyVolts, "0.#")} V {F(d.SupplyMa / 1000.0, "0.#")} A supply");
        var srcV = supply.Kind == "mains" ? 5 : supply.Volts;
        var srcA = supply.Ma / 1000.0;
        var src = supply.Kind switch { "mains" => "PS1", "battery" => "BT1", _ => "PSU1" };

        // Loads, grouped by the voltage they need.
        var parts = d.Parts.Select(p => (Part: p, Spec: Catalog.Part(p.Part))).Where(x => x.Spec is not null).Select(x => (x.Part, Spec: x.Spec!)).ToList();
        var boardPeak = (board.IdleMa + 140) / 1000.0;
        var boardIdle = board.IdleMa / 1000.0;
        var battery = supply.Kind == "battery";
        if (battery && board.Family == "rpi") issues.Add(new("error", "A Raspberry Pi can't run from a single 18650 cell; use a 5.1 V 3 A supply."));

        double l12Peak = 0, l12Idle = 0, l5Peak = 0, l5Idle = 0, l33Peak = 0, l33Idle = 0;
        var loads12 = new List<string>(); var loads5 = new List<string>(); var loads33 = new List<string>();
        var stripCurrents = new List<(PartConfig P, PartSpec S, double PeakA, double Volts)>();
        foreach (var (p, s) in parts)
        {
            if (s.Interface == PartInterface.LedStrip)
            {
                var (pixA, _, _, _) = StripSpec(s.Id);
                var leds = DeviceDesign.Option(p, s, "leds", 60);
                var peak = leds * pixA;
                var v = s.Supply == "12V" ? 12 : 5;
                stripCurrents.Add((p, s, peak, v));
                if (v == 12) { l12Peak += peak; l12Idle += leds * 0.001; loads12.Add(p.Name); }
                else { l5Peak += peak; l5Idle += leds * 0.001; loads5.Add(p.Name); }
                continue;
            }
            var ma = s.ActiveMa / 1000.0;
            if (s.Supply == "5V") { l5Peak += ma; if (s.Interface != PartInterface.Relay) l5Idle += ma; loads5.Add(p.Name); }
            else if (s.Supply != "passive" && s.Interface != PartInterface.Internal) { l33Peak += ma; l33Idle += ma; loads33.Add(p.Name); }
        }

        // ---- supply block
        var supplyTitle = supply.Kind switch
        {
            "mains" => "HLK-PM01 AC-DC",
            "battery" => "18650 Li-ion cell",
            "usb" => "USB supply",
            _ => "DC power supply",
        };
        bom.Add(new BomItem(src, "power", supplyTitle, supply.Label, 1, "Your chosen supply.", false));
        if (supply.Kind == "mains")
        {
            srails.Add(new SchematicRail("mains", "230 V AC", 230, "#ff8a5c"));
            bom.Add(new BomItem("F1", "protection", "Slow-blow fuse", "T 500 mA, 250 V", 1, "Protects the mains side of the HLK-PM01.", true));
            bom.Add(new BomItem("RV1", "protection", "Varistor", "10D561K", 1, "Clamps mains spikes before the HLK-PM01.", true));
            issues.Add(new("warning", "Mains wiring: keep 6 mm between 230 V and low-voltage tracks, use an enclosure, and have an electrician check it."));
        }
        if (battery)
        {
            bom.Add(new BomItem("U3", "power", "TP4056 charger with protection", "1 A Li-ion charger, DW01 protection", 1, "Charges the 18650 safely over USB.", true));
        }

        // ---- 12 V rail
        if (l12Peak > 0)
        {
            if (Math.Abs(srcV - 12) < 0.5)
                rails.Add(new Rail("12v", "12 V", 12, supply.Label, src, srcA, 0, 0, loads12, null));
            else if (srcV > 12.5)
            {
                var (name, max) = Buck(l12Peak, srcV);
                bom.Add(new BomItem("U4", "power", name, $"{F(srcV, "0")} V to 12 V, {F(max, "0")} A", 1, $"The 12 V strip needs 12 V; your supply is {F(srcV, "0")} V.", true));
                rails.Add(new Rail("12v", "12 V", 12, name, "U4", max, 0, 0, loads12, "src"));
            }
            else
            {
                issues.Add(new("error", $"{string.Join(", ", loads12)} need 12 V but the supply is {F(srcV, "0.#")} V. Pick a 12 V PSU; boost converters can't deliver LED-strip currents."));
                rails.Add(new Rail("12v", "12 V (missing)", 12, "none", src, 0, 0, 0, loads12, null));
            }
        }

        // ---- 5 V rail (board VIN, 5 V parts, 5 V strips)
        var boardOn5 = !battery;
        var need5 = boardOn5 || l5Peak > 0;
        if (need5)
        {
            var peak5 = l5Peak + (boardOn5 ? boardPeak + l33Peak : 0);
            var loadsAll5 = new List<string>(loads5);
            if (boardOn5) loadsAll5.Insert(0, $"{board.Name} (VIN)");
            if (Math.Abs(srcV - 5) < 0.3)
                rails.Add(new Rail("5v", $"{F(srcV, "0.#")} V", srcV, supply.Label, src, srcA, peak5, 0, loadsAll5, null));
            else if (srcV > 5.5)
            {
                // Strips draw straight from their own supply section; the buck only feeds logic (and small 5 V parts).
                var logic5 = peak5 - stripCurrents.Where(x => x.Volts == 5).Sum(x => x.PeakA);
                var stripOn5 = stripCurrents.Any(x => x.Volts == 5);
                var buckLoad = stripOn5 ? peak5 : logic5;
                var (name, max) = Buck(buckLoad, srcV);
                bom.Add(new BomItem("U2", "power", name, $"{F(srcV, "0")} V to 5 V, {F(max, "0")} A", 1,
                    $"Steps your {F(srcV, "0")} V supply down to 5 V for the {board.Name}{(loads5.Count > 0 ? " and " + string.Join(", ", loads5) : "")}. Set it to 5.0 V with a multimeter BEFORE connecting the board.", true));
                rails.Add(new Rail("5v", "5 V", 5, name, "U2", max, peak5, 0, loadsAll5, "src"));
                if (stripOn5) issues.Add(new("warning", $"A 5 V strip on a {F(srcV, "0")} V supply needs a big buck converter. A 5 V PSU for the strip (or a WS2815 12 V strip) is simpler."));
            }
            else if (battery)
            {
                bom.Add(new BomItem("U5", "power", "MT3608 boost module", "3.7 V to 5 V, 1 A (2 A switch)", 1, $"Boosts the cell to 5 V for {string.Join(", ", loads5)}.", true));
                rails.Add(new Rail("5v", "5 V", 5, "MT3608 boost", "U5", 0.8, l5Peak, 0, loads5, "src"));
                if (l5Peak > 0.8) issues.Add(new("error", "Running 5 V loads this big from one 18650 cell won't work. Use a mains supply."));
            }
            else
            {
                issues.Add(new("error", $"A {F(srcV, "0.#")} V supply is too low for the 5 V loads."));
                rails.Add(new Rail("5v", "5 V (missing)", 5, "none", src, 0, peak5, 0, loadsAll5, null));
            }
        }

        // ---- 3.3 V rail
        if (battery)
        {
            bom.Add(new BomItem("U6", "power", "RT9080-33 LDO", "3.3 V 600 mA, 2 uA quiescent", 1, "Regulates the cell (3.0 to 4.2 V) to 3.3 V on the 3V3 pin. Bypasses the board's USB regulator.", true));
            rails.Add(new Rail("3v3", "3.3 V", 3.3, "RT9080-33 LDO", "U6", 0.6, boardPeak + l33Peak, boardIdle + l33Idle, [$"{board.Name} (3V3)", .. loads33], "src"));
            var avgMa = (boardIdle + l33Idle) * 1000;
            var hours = 3000 / avgMa * 0.85;
            runtime = $"About {F(hours, "0")} h ({F(hours / 24, "0.0")} days) on one 3000 mAh cell with Wi-Fi always on ({F(avgMa, "0")} mA average).";
            issues.Add(new("warning", runtime + " Use ESPHome deep_sleep, or Thread/Zigbee on the ESP32-C6, for months of battery life."));
        }
        else
        {
            rails.Add(new Rail("3v3", "3.3 V", 3.3, board.Family == "rpi" ? "Pi on-board regulator" : "Board LDO (AMS1117 / onboard)", "U1", board.Regulator3V3Ma / 1000.0, l33Peak + (board.Family == "rpi" ? 0 : boardPeak * 0.9), l33Idle, [board.Family == "rpi" ? "Pi SoC" : "ESP chip + radio", .. loads33], "5v"));
        }

        // ---- LED strips: voltage drop, injection, wires, fuses, extra PSUs, data line
        var stripN = 0;
        foreach (var (p, s, peakA, v) in stripCurrents)
        {
            stripN++;
            var (pixA, ohmPerM, maxDrop, chip) = StripSpec(s.Id);
            var leds = (int)DeviceDesign.Option(p, s, "leds", 60);
            var perM = Math.Max(1, DeviceDesign.Option(p, s, "perMeter", 60));
            var lengthM = leds / perM;
            var dropUnfed = peakA * ohmPerM * lengthM / 2;
            var recommended = 1;
            while (recommended < 64 && DropFor(peakA, ohmPerM, lengthM, recommended) > maxDrop) recommended++;
            var chosen = (int)DeviceDesign.Option(p, s, "feeds", 0);
            var feeds = chosen <= 0 ? recommended : chosen;
            var drop = DropFor(peakA, ohmPerM, lengthM, feeds);
            var segA = peakA / feeds;
            var feedLen = Math.Max(0.1, DeviceDesign.Option(p, s, "feedWireM", 1));
            var (awg, wireDrop) = PickWire(segA, feedLen, v * 0.03);
            var endV = v - drop - wireDrop;
            var fuse = FuseSizes.FirstOrDefault(f => f >= segA * 1.25, 30);
            var feedAt = Enumerable.Range(0, feeds).Select(i => Math.Round(i * lengthM / feeds, 2)).ToList();

            var railId = v == 12 ? "12v" : "5v";
            var rail = rails.FirstOrDefault(r => r.Id == railId);
            var available = rail?.CapacityA ?? 0;
            var otherOnRail = (rail?.PeakA ?? 0) - (v == 5 ? peakA : 0);
            var psus = 1;
            double? cap = null;
            if (peakA + Math.Max(0, otherOnRail) > available && available > 0)
            {
                var biggest = Supplies.Where(x => x.Kind == "psu" && Math.Abs(x.Volts - v) < 0.5).Max(x => x.Ma) / 1000.0;
                psus = (int)Math.Ceiling(peakA * 1.15 / biggest);
                cap = Math.Floor(Math.Max(0, available - Math.Max(0, otherOnRail)) / peakA * 100);
                var better = Supplies.Where(x => x.Kind == "psu" && Math.Abs(x.Volts - v) < 0.5 && x.Ma / 1000.0 >= peakA * 1.15 + Math.Max(0, otherOnRail)).OrderBy(x => x.Ma).FirstOrDefault();
                issues.Add(new("warning", $"{p.Name} can draw {F(peakA, "0.0")} A at full white but the {F(v, "0")} V supply gives {F(available, "0.0")} A. " +
                    (better is not null ? $"Use a {better.Label}" : $"Split it over {psus} x {F(v, "0")} V {F(biggest, "0")} A supplies (common GND, never join their V+)") +
                    $", or cap brightness at {F(cap.Value, "0")}% (ESPHome max_power / color_correct).", p.Id));
            }

            var (data, dataFix) = DataAdvice(DeviceDesign.Option(p, s, "dataWireM", 0.3));
            if (feeds < recommended)
                issues.Add(new("warning", $"{p.Name}: with {feeds} feed point{(feeds > 1 ? "s" : "")} the far end sags to {F(endV, "0.00")} V at full white and turns {(v == 5 ? "orange/red" : "dim and pinkish")}. Inject power at {recommended} points.", p.Id));
            if (awg == 0)
                issues.Add(new("error", $"{p.Name}: {F(segA, "0.0")} A over {F(feedLen, "0.#")} m is too much for any sensible wire. Move the PSU closer or use more feed points.", p.Id));
            if (DeviceDesign.Option(p, s, "dataWireM", 0.3) > 15)
                issues.Add(new("warning", $"{p.Name}: {data}", p.Id));

            strips.Add(new StripPlan(p.Id, p.Name, chip, v, leds, Math.Round(lengthM, 2), Math.Round(peakA, 2), Math.Round(dropUnfed, 2), feeds, recommended,
                Math.Round(endV, 2), v == 5 ? 4.5 : 10.5, feedAt, awg == 0 ? "none fits" : $"{awg} AWG", Math.Round(wireDrop, 3),
                $"{F(fuse, "0.#")} A", psus, cap, data, dataFix));

            bom.Add(new BomItem($"C{stripN}", "power", "Electrolytic capacitor", $"1000 uF {(v == 12 ? "25" : "16")} V", feeds, "Across + and GND at each feed point: absorbs the inrush when the strip switches on.", true));
            bom.Add(new BomItem($"F{stripN + 1}", "protection", "Inline blade fuse + holder", $"{F(fuse, "0.#")} A", feeds, $"One per feed wire ({F(segA, "0.0")} A each), so a short can't melt the wiring.", true));
            bom.Add(new BomItem($"W{stripN}", "wiring", "Silicone feed wire pair (red/black)", awg == 0 ? "-" : $"{awg} AWG, {F(feedLen * feeds, "0.#")} m total", 1, $"{feeds} feed run{(feeds > 1 ? "s" : "")} of {F(feedLen, "0.#")} m; drops {F(wireDrop * 1000, "0")} mV at full load.", true));
            bom.Add(new BomItem($"R{stripN}", "signal", "Resistor", "330 ohm 1/4 W", 1, "In series with DATA, close to the first pixel: damps ringing on the data line.", true));
        }
        if (stripCurrents.Count > 0)
            bom.Add(new BomItem("U7", "signal", "74AHCT125 level shifter", "3.3 V to 5 V, quad buffer (powered from 5 V)", 1, "Lifts the ESP's 3.3 V data to the 5 V logic level the pixels need.", true));

        // ---- passives for sensors
        var rN = 10;
        foreach (var (p, s) in parts)
        {
            if (s.Id == "dht22") bom.Add(new BomItem($"R{rN++}", "signal", "Resistor", "10 k pull-up to 3.3 V", 1, $"{p.Name}: DHT22 data needs a pull-up (skip it if you use a 3-pin breakout).", true));
            if (s.Id == "relay") bom.Add(new BomItem($"K{rN++}", "note", "(included on module)", "transistor + flyback diode", 0, $"{p.Name}: the relay module already has its driver and flyback diode.", true));
        }
        var oneWireBuses = parts.Where(x => x.Spec.Interface == PartInterface.OneWire).Select(x => x.Part.Pins.GetValueOrDefault("data")).Distinct().ToList();
        foreach (var bus in oneWireBuses)
            bom.Add(new BomItem($"R{rN++}", "signal", "Resistor", "4.7 k pull-up to 3.3 V", 1, $"1-Wire bus on {bus}: one pull-up per bus, not per sensor.", true));
        if (parts.Any(x => x.Spec.Interface == PartInterface.I2c))
            bom.Add(new BomItem($"R{rN++}", "signal", "Resistors (if not on breakouts)", "2 x 4.7 k pull-ups on SDA/SCL", 1, "Most I2C breakouts already have them; only one set is needed per bus.", true));
        bom.Insert(1, new BomItem("U1", "controller", board.Name, board.Chip, 1, "The controller.", false));
        foreach (var (p, s) in parts.Where(x => x.Spec.Interface != PartInterface.Internal))
            bom.Add(new BomItem(p.Id.ToUpperInvariant(), "part", s.Name, p.Name, 1, s.Summary, false));
        bom.Add(new BomItem("W0", "wiring", "Dupont / solid-core hook-up wire", "22 AWG for signals", 1, "Signals and sensor power.", true));

        // ---- recompute rail loads with upstream conversion, and check capacities
        var finalRails = new List<Rail>();
        foreach (var r in rails) finalRails.Add(r);
        var r12 = finalRails.FirstOrDefault(r => r.Id == "12v");
        if (r12 is not null) finalRails[finalRails.IndexOf(r12)] = r12 with { PeakA = l12Peak, IdleA = l12Idle };
        var r5 = finalRails.FirstOrDefault(r => r.Id == "5v");
        // Source load: everything converted back to the supply's voltage.
        double SrcLoad(bool peak)
        {
            double a = 0;
            var p12 = peak ? l12Peak : l12Idle;
            var p5 = (peak ? l5Peak : l5Idle) + (boardOn5 ? (peak ? boardPeak + l33Peak : boardIdle + l33Idle) : 0);
            var p33 = battery ? (peak ? boardPeak + l33Peak : boardIdle + l33Idle) : 0;
            a += Math.Abs(srcV - 12) < 0.5 ? p12 : srcV > 12.5 ? p12 * 12 / (srcV * 0.9) : 0;
            a += Math.Abs(srcV - 5) < 0.3 ? p5 : srcV > 5.5 ? p5 * 5 / (srcV * 0.9) : battery ? p5 * 5 / (srcV * 0.85) : 0;
            a += p33;
            return a;
        }
        var srcPeak = SrcLoad(true);
        var srcIdle = SrcLoad(false);
        var srcRail = new Rail("src", supply.Kind == "mains" ? "Mains → 5 V" : $"{F(supply.Volts, "0.#")} V in", srcV, supply.Label, src, srcA, Math.Round(srcPeak, 2), Math.Round(srcIdle, 3), [], null);
        finalRails.Insert(0, srcRail);
        // Collapse rails that are the source itself.
        finalRails = finalRails.Where(r => !(r.Id != "src" && r.FedFrom is null && Math.Abs(r.Volts - srcV) < 0.3 && r.Id != "3v3") || r.Label.Contains("missing")).ToList();
        if (srcPeak > srcA && stripCurrents.Count == 0)
            issues.Add(new("warning", $"The supply gives {F(srcA, "0.0#")} A but the design can draw {F(srcPeak, "0.00")} A: expect brownout resets."));
        foreach (var r in finalRails.Where(r => r.Id is "5v" or "12v" && r.FedFrom == "src" && r.PeakA > r.CapacityA && r.CapacityA > 0))
            issues.Add(new("warning", $"{r.Source} gives {F(r.CapacityA, "0.#")} A on the {r.Label} rail but the loads can draw {F(r.PeakA, "0.0")} A."));
        if (supply.Kind != "battery" && supply.Kind != "mains" && board.Family != "rpi" && srcV > 5.5 && !rails.Any(r => r.Id == "5v" && r.FedFrom == "src"))
            issues.Add(new("error", $"Never feed {F(srcV, "0")} V into the board's 5V/VIN pin: it needs a buck converter."));
        if (board.Family == "rpi" && supply.Kind == "usb" && supply.Ma < 2500)
            issues.Add(new("warning", $"A {board.Name} wants a 5.1 V {(board.Id == "rpi-4" ? "3" : "2.5")} A supply; weaker ones cause undervoltage throttling."));

        finalRails = finalRails.Select(r => r with { PeakA = Math.Round(r.PeakA, 3), IdleA = Math.Round(r.IdleA, 3) }).ToList();
        var schematic = Draw(d, board, supply, finalRails, strips, parts);
        return new CircuitPlan(supply.Label, finalRails, bom, strips, issues, schematic, runtime);
    }

    private static double DropFor(double totalA, double ohmPerM, double lengthM, int feeds)
    {
        // Each section is fed at its start and the load is spread evenly along it: drop = I R / 2.
        var segL = lengthM / feeds;
        var segA = totalA / feeds;
        return segA * ohmPerM * segL / 2;
    }

    private static (int Awg, double DropV) PickWire(double amps, double meters, double maxDrop)
    {
        foreach (var (awg, maxA, ohm) in Wires)
        {
            var drop = amps * ohm * meters * 2;
            if (amps <= maxA && drop <= maxDrop) return (awg, drop);
        }
        var (a, _, o) = Wires[^1];
        var d = amps * o * meters * 2;
        return amps <= 18 ? (a, d) : (0, d);
    }

    private static (string Data, string Fix) DataAdvice(double meters) => meters switch
    {
        <= 1 => ($"{F(meters, "0.#")} m data run: fine.", "74AHCT125 at the ESP, 330 ohm at the strip."),
        <= 5 => ($"{F(meters, "0.#")} m data run: needs a clean 5 V signal.", "74AHCT125 at the ESP, run DATA twisted with GND, 330 ohm at the strip."),
        <= 15 => ($"{F(meters, "0.#")} m data run: the edge degrades and pixels flicker.", "Put a sacrificial pixel (or a 74HCT14 buffer) at the strip end, or move the ESP next to the strip."),
        _ => ($"{F(meters, "0.#")} m data run: too long for a single-ended 5 V signal.", "Use an RS-485 differential pair: a MAX485/SP3485 module at the ESP and another at the strip over Cat5e."),
    };

    // ------------------------------------------------------------ live state

    /// <summary>Rail loads and strip end voltages for the current light levels (0..1 per strip, relay on/off).</summary>
    public static CircuitLive Live(DeviceConfig d, IReadOnlyDictionary<string, double> stripLevels, IReadOnlyDictionary<string, bool> relays)
    {
        var plan = Plan(d);
        var board = Catalog.Board(d.Board) ?? Catalog.Boards[0];
        var loads = new Dictionary<string, double>();
        var ends = new Dictionary<string, double>();
        double strip5 = 0, strip12 = 0, other5 = 0;
        foreach (var s in plan.Strips)
        {
            var level = stripLevels.GetValueOrDefault(s.PartId);
            var a = s.PeakA * level;
            if (s.Volts == 12) strip12 += a; else strip5 += a;
            var spec = StripSpec(s.Volts == 12 ? "ws2815" : "ws2812b");
            var drop = DropFor(a, spec.OhmPerM, s.LengthM, s.Feeds) + s.FeedWireDropV * level;
            ends[s.PartId] = Math.Round(s.Volts - drop, 2);
        }
        foreach (var p in d.Parts)
            if (Catalog.Part(p.Part) is { Interface: PartInterface.Relay } rs && relays.GetValueOrDefault(p.Id)) other5 += rs.ActiveMa / 1000.0;

        var boardA = (board.IdleMa + 60) / 1000.0;
        string? overload = null;
        foreach (var r in plan.Rails)
        {
            double a = r.Id switch
            {
                "12v" => strip12,
                "5v" => strip5 + other5 + (d.SupplyKind == "battery" ? 0 : boardA),
                "3v3" => boardA * 0.8,
                _ => 0,
            };
            if (r.Id == "src")
            {
                var v = r.Volts;
                a = (Math.Abs(v - 12) < 0.5 ? strip12 : v > 12.5 ? strip12 * 12 / (v * 0.9) : 0)
                    + (Math.Abs(v - 5) < 0.3 ? strip5 + other5 + boardA : v > 5.5 ? (strip5 + other5 + boardA) * 5 / (v * 0.9) : boardA);
            }
            loads[r.Id] = Math.Round(a, 3);
            if (r.CapacityA > 0 && a > r.CapacityA && overload is null)
                overload = $"{r.Label} rail: {F(a, "0.00")} A from {r.Source} rated {F(r.CapacityA, "0.0#")} A";
        }
        // A strip so starved the board's own rail collapses: on a shared 5 V rail the end voltage is the rail.
        return new CircuitLive(loads, ends, overload);
    }

    // ------------------------------------------------------------ schematic

    private static Schematic Draw(DeviceConfig d, BoardSpec board, SupplyOption supply, IReadOnlyList<Rail> rails,
        IReadOnlyList<StripPlan> strips, List<(PartConfig Part, PartSpec Spec)> parts)
    {
        var srails = new List<SchematicRail>();
        string Color(double v) => v >= 100 ? "#ff8a5c" : v >= 20 ? "#ff6b9a" : v >= 11 ? "#f5b445" : v >= 4.5 ? "#ff6b6b" : "#ffa94d";
        foreach (var r in rails) srails.Add(new SchematicRail(r.Id, r.Label, r.Volts, Color(r.Volts)));
        srails.Add(new SchematicRail("gnd", "GND", 0, "#9aa7bf"));
        var blocks = new List<SchematicBlock>();
        var links = new List<SchematicLink>();
        var srcRail = rails.First(r => r.Id == "src");

        // Column 0: supply and converters.
        var srcPins = new List<SchematicPin> { new("+", "src", "out"), new("-", "gnd", "gnd") };
        if (supply.Kind == "mains") srcPins.Insert(0, new("AC L/N", "mains", "power"));
        blocks.Add(new SchematicBlock(srcRail.SourceRef, supply.Kind switch { "mains" => "HLK-PM01", "battery" => "18650 cell", "usb" => "USB supply", _ => "PSU" },
            supply.Label, "supply", 0, srcPins));
        foreach (var r in rails.Where(r => r.FedFrom is not null && r.Id != "3v3" && r.SourceRef != "U1"))
            blocks.Add(new SchematicBlock(r.SourceRef, r.Source, $"{rails.First(x => x.Id == r.FedFrom).Label} → {r.Label}, {F(r.CapacityA, "0.#")} A", "regulator", 0,
                [new("IN", r.FedFrom!, "power"), new("OUT", r.Id, "out"), new("GND", "gnd", "gnd")]));
        var r33 = rails.FirstOrDefault(r => r.Id == "3v3");
        if (r33 is not null && r33.SourceRef != "U1")
            blocks.Add(new SchematicBlock(r33.SourceRef, r33.Source, $"→ 3.3 V, {F(r33.CapacityA, "0.#")} A", "regulator", 0,
                [new("IN", r33.FedFrom ?? "src", "power"), new("OUT", "3v3", "out"), new("GND", "gnd", "gnd")]));

        // Column 1: controller.
        var rail5 = rails.FirstOrDefault(r => r.Id == "5v")?.Id ?? (Math.Abs(srcRail.Volts - 5) < 0.3 ? "src" : null);
        var mcuPins = new List<SchematicPin>();
        if (d.SupplyKind == "battery") mcuPins.Add(new("3V3", "3v3", "power"));
        else mcuPins.Add(new(board.Family == "rpi" ? "5V" : "VIN 5V", rail5 ?? "src", "power"));
        if (d.SupplyKind != "battery" && board.Family != "rpi") mcuPins.Add(new("3V3 out", "3v3", "out"));
        mcuPins.Add(new("GND", "gnd", "gnd"));
        var usedPins = parts.SelectMany(x => x.Part.Pins.Values).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(PinOrder).ToList();
        foreach (var pin in usedPins) mcuPins.Add(new(pin, pin, "signal"));
        blocks.Add(new SchematicBlock("U1", board.Name, board.Chip, "mcu", 1, mcuPins));

        // Level shifter for strips.
        if (strips.Count > 0)
            blocks.Add(new SchematicBlock("U7", "74AHCT125", "3.3 → 5 V buffer", "ic", 2,
                [new("VCC", rail5 ?? "src", "power"), new("GND", "gnd", "gnd"), .. strips.Select((s, i) => new SchematicPin($"A{i + 1}→Y{i + 1}", s.PartId, "signal"))]));

        // Column 3: parts.
        foreach (var (p, s) in parts.Where(x => x.Spec.Interface != PartInterface.Internal))
        {
            var refName = p.Id.ToUpperInvariant();
            var pins = new List<SchematicPin>();
            string? railFor = s.Supply switch
            {
                "12V" => rails.Any(r => r.Id == "12v") ? "12v" : "src",
                "5V" => rail5 ?? "src",
                "passive" => null,
                _ => "3v3",
            };
            if (s.Interface == PartInterface.Relay) railFor = rail5 ?? "src";
            if (railFor is not null) pins.Add(new(s.Supply == "12V" ? "+12V" : s.Supply == "5V" || s.Interface == PartInterface.Relay ? "+5V" : "VCC", railFor, "power"));
            foreach (var role in s.PinRoles) pins.Add(new(role.ToUpperInvariant(), p.Pins.GetValueOrDefault(role) ?? "?", "signal"));
            pins.Add(new("GND", "gnd", "gnd"));
            var strip = strips.FirstOrDefault(x => x.PartId == p.Id);
            var subtitle = strip is not null
                ? $"{strip.Leds} LEDs, {F(strip.LengthM, "0.#")} m, {F(strip.PeakA, "0.0")} A peak, {strip.Feeds} feed{(strip.Feeds > 1 ? "s" : "")}"
                : s.Name;
            blocks.Add(new SchematicBlock(refName, p.Name, subtitle, s.Interface == PartInterface.LedStrip ? "strip" : "part", 3, pins, s.Id));

            foreach (var role in s.PinRoles)
            {
                var pin = p.Pins.GetValueOrDefault(role);
                if (pin is null) continue;
                var inline = new List<SchematicInline>();
                var kind = s.OutputRoles.Contains(role) ? "out" : "in";
                if (s.Interface == PartInterface.LedStrip)
                {
                    inline.Add(new("ic", "74AHCT125"));
                    inline.Add(new("resistor", "330 Ω"));
                    links.Add(new SchematicLink("U1", pin, refName, role.ToUpperInvariant(), pin, kind, inline, strip?.DataFix));
                    continue;
                }
                if (s.Id == "dht22") inline.Add(new("pullup", "10 k to 3.3 V"));
                if (s.Interface == PartInterface.OneWire) inline.Add(new("pullup", "4.7 k to 3.3 V"));
                if (s.Id is "reed" or "button") inline.Add(new("note", "INPUT_PULLUP"));
                if (s.Interface == PartInterface.I2c) inline.Add(new("note", role == "sda" ? "SDA (shared bus)" : "SCL (shared bus)"));
                links.Add(new SchematicLink("U1", pin, refName, role.ToUpperInvariant(), pin, kind, inline));
            }
        }
        return new Schematic(srails, blocks, links);
    }

    private static int PinOrder(string pin) => int.TryParse(new string(pin.Where(char.IsDigit).ToArray()), out var n) ? n : 999;
}
