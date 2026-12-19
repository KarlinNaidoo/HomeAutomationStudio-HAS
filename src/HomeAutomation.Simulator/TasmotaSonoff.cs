using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeAutomation.Simulator;

public enum SonoffModel { BasicR2, PowR2, Dual, RgbBulb }

/// <summary>
/// Imitates a Sonoff flashed with Tasmota 14.x using Tasmota's native discovery
/// (tasmota/discovery/&lt;MAC&gt;/config), default full topic %prefix%/%topic%/.
/// </summary>
public sealed class TasmotaSonoff : SimulatedDevice
{
    private readonly string _mac;
    private readonly SonoffModel _model;
    private readonly bool[] _power;
    private int _dimmer = 100;
    private (int R, int G, int B) _color = (255, 255, 255);
    private double _powerW;
    private double _energyTotal = 12.345;

    public TasmotaSonoff(string topic, string mac, SonoffModel model, string? friendlyName = null)
    {
        _friendlyName = friendlyName;
        Topic = topic;
        _mac = mac.ToUpperInvariant();
        _model = model;
        _power = new bool[model == SonoffModel.Dual ? 2 : 1];
    }

    public string Topic { get; }
    public override string ClientId => $"DVES_{_mac[^6..]}";
    public bool Power(int index = 1) => _power[index - 1];
    public int Dimmer => _dimmer;
    public (int R, int G, int B) Color => _color;

    /// <summary>Simulated load (W) while the relay is on.</summary>
    public double LoadWatts { get; set; } = 60;

    /// <summary>Raised when a relay changes (index from 1, new state), whether by command or button.</summary>
    public event Action<int, bool>? PowerChanged;

    /// <summary>Raised when the light dimmer or colour changes.</summary>
    public event Action? LightChanged;

    public int RelayCount => _power.Length;

    /// <summary>The device's local clock (Tasmota reports local time). The sandbox sets its simulated clock; default: this PC's clock.</summary>
    public Func<DateTimeOffset>? TimeSource { get; set; }
    private DateTimeOffset LocalNow => TimeSource?.Invoke() ?? DateTimeOffset.Now;
    private readonly DateTimeOffset _bootedAt = DateTimeOffset.UtcNow;

    /// <summary>Tasmota's uptime format, e.g. 1T02:03:04, counted from when this firmware instance booted.</summary>
    public string Uptime
    {
        get
        {
            var up = DateTimeOffset.UtcNow - _bootedAt;
            if (up < TimeSpan.Zero) up = TimeSpan.Zero;
            return $"{(int)up.TotalDays}T{up.Hours:00}:{up.Minutes:00}:{up.Seconds:00}";
        }
    }

    private string TimeText => LocalNow.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Wi-Fi signal in dBm reported in telemetry.</summary>
    public int WifiSignal { get; set; } = -60;
    public SonoffModel Model => _model;
    public string Mac => _mac;
    public double EnergyTotalKwh => _energyTotal;
    public double PowerWatts => _powerW;
    private DateTimeOffset _lastEnergyAt = DateTimeOffset.UtcNow;

    public override IEnumerable<string> DiscoveryTopics =>
        HasEnergy ? [$"tasmota/discovery/{_mac}/config", $"tasmota/discovery/{_mac}/sensors"] : [$"tasmota/discovery/{_mac}/config"];

    protected override (string Topic, string Payload) LastWill => ($"tele/{Topic}/LWT", "Offline");
    protected override IEnumerable<string> CommandSubscriptions => [$"cmnd/{Topic}/+"];

    private bool IsLight => _model == SonoffModel.RgbBulb;
    private bool HasEnergy => _model == SonoffModel.PowR2;

    protected override async Task AnnounceAsync()
    {
        var rl = new JsonArray();
        for (var i = 0; i < 8; i++) rl.Add(i < _power.Length ? (IsLight ? 2 : 1) : 0);
        var fn = new JsonArray();
        for (var i = 0; i < 8; i++) fn.Add(i < _power.Length ? (_power.Length == 1 ? Name : $"{Name} {i + 1}") : null);
        var config = new JsonObject
        {
            ["ip"] = Ip,
            ["dn"] = Name,
            ["fn"] = fn,
            ["hn"] = $"{Topic}-{_mac[^4..]}",
            ["mac"] = _mac,
            ["md"] = ModelName,
            ["ty"] = 0,
            ["if"] = 0,
            ["ofln"] = "Offline",
            ["onln"] = "Online",
            ["state"] = new JsonArray("OFF", "ON", "TOGGLE", "HOLD"),
            ["sw"] = "14.4.1",
            ["t"] = Topic,
            ["ft"] = "%prefix%/%topic%/",
            ["tp"] = new JsonArray("cmnd", "stat", "tele"),
            ["rl"] = rl,
            ["lt_st"] = IsLight ? 3 : 0,
            ["so"] = new JsonObject { ["4"] = 0, ["11"] = 0, ["13"] = 0, ["17"] = 0, ["20"] = 0, ["30"] = 0, ["68"] = 0 },
        };
        await PublishAsync($"tasmota/discovery/{_mac}/config", config.ToJsonString(), retain: true).ConfigureAwait(false);
        if (HasEnergy)
            await PublishAsync($"tasmota/discovery/{_mac}/sensors", new JsonObject { ["sn"] = SensorJson() }.ToJsonString(), retain: true).ConfigureAwait(false);
        await PublishAsync($"tele/{Topic}/LWT", "Online", retain: true).ConfigureAwait(false);
        await PublishAsync($"tele/{Topic}/STATE", StateJson().ToJsonString()).ConfigureAwait(false);
    }

    private readonly string? _friendlyName;

    /// <summary>When set, energy is added by the caller (simulated time) instead of measured in real time.</summary>
    public bool ExternalEnergyAccounting { get; set; }

    private string Name => _friendlyName ?? _model switch
    {
        SonoffModel.PowR2 => "Geyser",
        SonoffModel.Dual => "Garden",
        SonoffModel.RgbBulb => "Lounge Bulb",
        _ => "Kitchen Light",
    };

    private string ModelName => _model switch
    {
        SonoffModel.PowR2 => "Sonoff Pow R2",
        SonoffModel.Dual => "Sonoff Dual R2",
        SonoffModel.RgbBulb => "Sonoff B05",
        _ => "Sonoff Basic",
    };

    private string PowerKey(int i) => _power.Length == 1 ? "POWER" : $"POWER{i}";

    private JsonObject StateJson()
    {
        var j = new JsonObject { ["Time"] = TimeText, ["Uptime"] = Uptime, ["UptimeSec"] = (long)Math.Max(0, (DateTimeOffset.UtcNow - _bootedAt).TotalSeconds) };
        for (var i = 1; i <= _power.Length; i++) j[PowerKey(i)] = _power[i - 1] ? "ON" : "OFF";
        if (IsLight)
        {
            j["Dimmer"] = _dimmer;
            j["Color"] = $"{_color.R},{_color.G},{_color.B}";
        }
        j["Wifi"] = new JsonObject { ["RSSI"] = Math.Clamp(2 * (WifiSignal + 100), 0, 100), ["Signal"] = WifiSignal };
        return j;
    }

    private JsonObject SensorJson() => new()
    {
        ["Time"] = TimeText,
        ["ENERGY"] = new JsonObject
        {
            ["TotalStartTime"] = "2026-01-01T00:00:00",
            ["Total"] = Math.Round(_energyTotal, 3),
            ["Today"] = 0.5,
            ["Power"] = Math.Round(_powerW, 1),
            ["Voltage"] = 231,
            ["Current"] = Math.Round(_powerW / 231, 3),
        },
    };

    protected override async Task OnCommandAsync(string topic, string payload)
    {
        var cmd = topic[(topic.LastIndexOf('/') + 1)..].ToUpperInvariant();
        var result = new JsonObject();
        if (cmd.StartsWith("POWER", StringComparison.Ordinal))
        {
            var idx = cmd.Length > 5 && int.TryParse(cmd[5..], out var n) ? n : 1;
            if (idx < 1 || idx > _power.Length) return;
            _power[idx - 1] = payload.ToUpperInvariant() switch
            {
                "ON" or "1" => true,
                "OFF" or "0" => false,
                "TOGGLE" or "2" => !_power[idx - 1],
                _ => _power[idx - 1],
            };
            result[PowerKey(idx)] = _power[idx - 1] ? "ON" : "OFF";
            Print($"{Clock()} MQT: stat/{Topic}/RESULT = {{\"{PowerKey(idx)}\":\"{(_power[idx - 1] ? "ON" : "OFF")}\"}}");
            PowerChanged?.Invoke(idx, _power[idx - 1]);
            await PublishAsync($"stat/{Topic}/{PowerKey(idx)}", _power[idx - 1] ? "ON" : "OFF").ConfigureAwait(false);
            if (HasEnergy) await UpdateEnergyAsync().ConfigureAwait(false);
        }
        else if (cmd == "DIMMER" && IsLight && int.TryParse(payload, out var d))
        {
            _dimmer = Math.Clamp(d, 0, 100);
            _power[0] = _dimmer > 0;
            result["POWER"] = _power[0] ? "ON" : "OFF";
            result["Dimmer"] = _dimmer;
            Print($"{Clock()} CMD: Dimmer {_dimmer}");
            LightChanged?.Invoke();
        }
        else if (cmd == "COLOR" && IsLight)
        {
            var parts = payload.TrimStart('#').Split(',');
            if (parts.Length >= 3)
                _color = (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[2], CultureInfo.InvariantCulture));
            else if (parts[0].Length >= 6)
                _color = (Convert.ToInt32(parts[0][..2], 16), Convert.ToInt32(parts[0][2..4], 16), Convert.ToInt32(parts[0][4..6], 16));
            _power[0] = true;
            result["POWER"] = "ON";
            result["Color"] = $"{_color.R},{_color.G},{_color.B}";
            Print($"{Clock()} CMD: Color {_color.R},{_color.G},{_color.B}");
            LightChanged?.Invoke();
        }
        else if (cmd == "STATE")
        {
            result = StateJson();
        }
        else
        {
            return;
        }
        await PublishAsync($"stat/{Topic}/RESULT", result.ToJsonString()).ConfigureAwait(false);
    }

    private Task UpdateEnergyAsync()
    {
        AccumulateEnergy();
        _powerW = _power[0] ? LoadWatts : 0;
        return PublishAsync($"tele/{Topic}/SENSOR", SensorJson().ToJsonString());
    }

    private void AccumulateEnergy()
    {
        var now = DateTimeOffset.UtcNow;
        if (!ExternalEnergyAccounting) _energyTotal += _powerW / 1000 * (now - _lastEnergyAt).TotalHours;
        _lastEnergyAt = now;
    }

    /// <summary>Adds energy used in simulated time (a sandbox running faster than real time).</summary>
    public void AddEnergyKwh(double kwh) => _energyTotal += kwh;

    /// <summary>Publishes the energy reading now, e.g. when the measured load changes.</summary>
    public Task ReportEnergyAsync() => HasEnergy ? UpdateEnergyAsync() : Task.CompletedTask;

    // Serial lines use the PC's clock like every other device's serial log in the sandbox; telemetry Time uses TimeSource.
    private static string Clock() => DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>Periodic telemetry, as Tasmota sends every TelePeriod seconds.</summary>
    public async Task SendTelemetryAsync()
    {
        await PublishAsync($"tele/{Topic}/STATE", StateJson().ToJsonString()).ConfigureAwait(false);
        if (HasEnergy) await UpdateEnergyAsync().ConfigureAwait(false);
    }

    /// <summary>Simulates pressing the physical button on the Sonoff.</summary>
    public async Task PressButtonAsync(int index = 1)
    {
        _power[index - 1] = !_power[index - 1];
        Print($"{Clock()} BTN: Button{index} pressed, POWER{(_power.Length == 1 ? "" : index.ToString(CultureInfo.InvariantCulture))} {(_power[index - 1] ? "ON" : "OFF")}");
        PowerChanged?.Invoke(index, _power[index - 1]);
        await PublishAsync($"stat/{Topic}/RESULT", new JsonObject { [PowerKey(index)] = _power[index - 1] ? "ON" : "OFF" }.ToJsonString()).ConfigureAwait(false);
        await PublishAsync($"stat/{Topic}/{PowerKey(index)}", _power[index - 1] ? "ON" : "OFF").ConfigureAwait(false);
        if (HasEnergy) await UpdateEnergyAsync().ConfigureAwait(false);
    }
}
