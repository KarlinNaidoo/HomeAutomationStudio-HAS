using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeAutomation.Core.Adapters;
using HomeAutomation.Core.Model;
using Microsoft.Extensions.Logging;

namespace HomeAutomation.Adapters.Mqtt;

/// <summary>Parsed Tasmota native discovery config (tasmota/discovery/&lt;MAC&gt;/config).</summary>
public sealed record TasmotaDevice
{
    public required string Mac { get; init; }
    public required string Topic { get; init; }
    public required string FullTopic { get; init; }
    public required string[] Prefixes { get; init; } // cmnd, stat, tele
    public required string Name { get; init; }
    public string? Hostname { get; init; }
    public string? Model { get; init; }
    public string? Firmware { get; init; }
    public string? Ip { get; init; }
    public string Online { get; init; } = "Online";
    public string Offline { get; init; } = "Offline";
    /// <summary>Relay types per slot: 0 none, 1 relay, 2 light, 3 shutter.</summary>
    public required int[] Relays { get; init; }
    /// <summary>Light subtype: 0 none, 1 dimmer, 2 CT, 3 RGB, 4 RGBW, 5 RGBCW.</summary>
    public int LightSubtype { get; init; }
    public string[] FriendlyNames { get; init; } = [];

    public string CommandTopic(string command) => Build(0) + command;
    public string StatTopic(string suffix) => Build(1) + suffix;
    public string TeleTopic(string suffix) => Build(2) + suffix;

    private string Build(int prefix)
    {
        var t = FullTopic.Replace("%prefix%", Prefixes[prefix]).Replace("%topic%", Topic)
            .Replace("%hostname%", Hostname ?? Topic).Replace("%id%", Mac.Length >= 6 ? Mac[^6..] : Mac);
        return t.EndsWith('/') ? t : t + "/";
    }

    /// <summary>Number of switchable outputs (relays and lights) this device exposes.</summary>
    public int PowerCount => Relays.Count(r => r is 1 or 2);

    /// <summary>All relay slots in use, shutters included; Tasmota numbers POWERn over all of them.</summary>
    public int RelaySlotCount => Relays.Count(r => r != 0);

    /// <summary>
    /// The POWER key for relay number <paramref name="relay"/> (1-based position in the "rl" list). Tasmota calls the
    /// output plain "POWER" only when the device has exactly one relay slot; otherwise POWERn uses the slot number, so
    /// shutters and gaps in the list keep the numbering of the remaining relays.
    /// </summary>
    public string PowerKey(int relay) => RelaySlotCount == 1 ? "POWER" : $"POWER{relay}";

    /// <summary>True when every topic derived from this config is a concrete MQTT topic (no wildcards, no empty levels).</summary>
    public bool HasValidTopics
        => MqttTopic.IsValidTopic(CommandTopic("POWER")) && MqttTopic.IsValidTopic(StatTopic("RESULT")) && MqttTopic.IsValidTopic(TeleTopic("STATE"));
}

/// <summary>
/// Adapter for stock Tasmota firmware (most Sonoff devices after flashing) using Tasmota's
/// native MQTT discovery. No Tasmota-side configuration is needed besides the MQTT broker address.
/// </summary>
public sealed class TasmotaAdapter(IMqttConnection mqtt) : IDeviceAdapter
{
    public const string AdapterId = "tasmota";
    public string Id => AdapterId;

    private static readonly Dictionary<string, string> Units = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Power"] = "W", ["ApparentPower"] = "VA", ["ReactivePower"] = "var", ["Voltage"] = "V", ["Current"] = "A",
        ["Total"] = "kWh", ["Today"] = "kWh", ["Yesterday"] = "kWh", ["Humidity"] = "%", ["Pressure"] = "hPa",
        ["Illuminance"] = "lx", ["CarbonDioxide"] = "ppm", ["Factor"] = "",
    };
    private static readonly HashSet<string> SkipKeys = new(StringComparer.OrdinalIgnoreCase) { "Time", "TempUnit", "PressureUnit", "TotalStartTime", "Period" };

    private readonly ConcurrentDictionary<string, Entry> _devices = new(StringComparer.Ordinal);
    private IAdapterContext? _ctx;
    private long _messages;

    public static string DeviceIdFor(string mac) => $"{AdapterId}:{mac.ToUpperInvariant()}";

    public async Task StartAsync(IAdapterContext context, CancellationToken cancellationToken)
    {
        _ctx = context;
        await mqtt.SubscribeAsync("tasmota/discovery/+/config", OnConfigAsync, cancellationToken).ConfigureAwait(false);
        await mqtt.SubscribeAsync("tasmota/discovery/+/sensors", OnSensorsConfigAsync, cancellationToken).ConfigureAwait(false);
    }

    public static TasmotaDevice? ParseConfig(string payload)
    {
        JsonObject? j;
        try { j = JsonNode.Parse(payload) as JsonObject; }
        catch (JsonException) { return null; }
        if (j is null || j["mac"]?.ToString() is not { Length: > 0 } mac || j["t"]?.ToString() is not { Length: > 0 } topic) return null;
        var fn = (j["fn"] as JsonArray)?.Select(n => n?.ToString() ?? "").ToArray() ?? [];
        return new TasmotaDevice
        {
            Mac = mac.ToUpperInvariant(),
            Topic = topic,
            FullTopic = j["ft"]?.ToString() ?? "%prefix%/%topic%/",
            Prefixes = (j["tp"] as JsonArray)?.Select(n => n!.ToString()).ToArray() is { Length: >= 3 } tp ? tp : ["cmnd", "stat", "tele"],
            Name = j["dn"]?.ToString() ?? fn.FirstOrDefault(f => f.Length > 0) ?? topic,
            Hostname = j["hn"]?.ToString(),
            Model = j["md"]?.ToString(),
            Firmware = j["sw"]?.ToString(),
            Ip = j["ip"]?.ToString(),
            Online = j["onln"]?.ToString() ?? "Online",
            Offline = j["ofln"]?.ToString() ?? "Offline",
            Relays = (j["rl"] as JsonArray)?.Select(n => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0).ToArray() ?? [],
            LightSubtype = j["lt_st"] is JsonValue lv && lv.TryGetValue<int>(out var lt) ? lt : 0,
            FriendlyNames = fn,
        } is { HasValidTopics: true } device ? device : null;
    }

    private async Task OnConfigAsync(MqttMessage msg)
    {
        Interlocked.Increment(ref _messages);
        var mac = msg.Topic.Split('/')[2].ToUpperInvariant();
        var id = DeviceIdFor(mac);
        if (msg.Payload.Length == 0)
        {
            if (_devices.TryRemove(id, out var gone))
            {
                gone.Unsubscribe();
                await _ctx!.DeviceRemovedAsync(id).ConfigureAwait(false);
            }
            return;
        }
        var cfg = ParseConfig(msg.PayloadText);
        if (cfg is null)
        {
            _ctx!.Logger.LogWarning("Malformed Tasmota discovery on {Topic} (bad JSON, missing fields or wildcard topics)", msg.Topic);
            return;
        }

        var entry = _devices.AddOrUpdate(id, _ => new Entry(cfg), (_, e) => { e.Config = cfg; e.Forgotten = false; return e; });
        await _ctx!.DeviceDiscoveredAsync(BuildDescriptor(id, entry)).ConfigureAwait(false);

        // Subscribe once per set of topics: a repeated config is a no-op, a changed topic replaces the old handlers.
        var key = cfg.StatTopic("") + "|" + cfg.TeleTopic("");
        lock (entry)
        {
            if (entry.SubscribedKey == key) return;
            entry.SubscribedKey = key;
        }
        entry.Unsubscribe(resetKey: false);
        var subs = new List<IDisposable>
        {
            await mqtt.SubscribeAsync(cfg.TeleTopic("LWT"), async m =>
            {
                var c = entry.Config;
                if (m.PayloadText != c.Online && m.PayloadText != c.Offline) return;
                await AnnounceIfForgottenAsync(id).ConfigureAwait(false);
                await _ctx.AvailabilityChangedAsync(id, m.PayloadText == c.Online).ConfigureAwait(false);
            }).ConfigureAwait(false),
            await mqtt.SubscribeAsync(cfg.StatTopic("RESULT"), async m => { await AnnounceIfForgottenAsync(id).ConfigureAwait(false); await OnStateJsonAsync(id, m).ConfigureAwait(false); }).ConfigureAwait(false),
            await mqtt.SubscribeAsync(cfg.TeleTopic("STATE"), async m => { await AnnounceIfForgottenAsync(id).ConfigureAwait(false); await OnStateJsonAsync(id, m).ConfigureAwait(false); }).ConfigureAwait(false),
            await mqtt.SubscribeAsync(cfg.TeleTopic("SENSOR"), async m => { await AnnounceIfForgottenAsync(id).ConfigureAwait(false); await OnSensorJsonAsync(id, m).ConfigureAwait(false); }).ConfigureAwait(false),
            await mqtt.SubscribeAsync(cfg.StatTopic("+"), async m => { await AnnounceIfForgottenAsync(id).ConfigureAwait(false); await OnStatPowerAsync(id, m).ConfigureAwait(false); }).ConfigureAwait(false),
        };
        entry.SetSubscriptions(subs);
    }

    /// <summary>The device was forgotten: its next message announces it again (as a new device).</summary>
    public Task ForgetAsync(string deviceId, CancellationToken cancellationToken)
    {
        if (_devices.TryGetValue(deviceId, out var entry)) entry.Forgotten = true;
        return Task.CompletedTask;
    }

    private async Task AnnounceIfForgottenAsync(string id)
    {
        if (!_devices.TryGetValue(id, out var entry) || !entry.Forgotten) return;
        entry.Forgotten = false;
        await _ctx!.DeviceDiscoveredAsync(BuildDescriptor(id, entry)).ConfigureAwait(false);
    }

    private async Task OnSensorsConfigAsync(MqttMessage msg)
    {
        Interlocked.Increment(ref _messages);
        var id = DeviceIdFor(msg.Topic.Split('/')[2]);
        if (!_devices.TryGetValue(id, out var entry) || msg.Payload.Length == 0) return;
        try
        {
            if (JsonNode.Parse(msg.PayloadText)?["sn"] is not JsonObject sn) return;
            var values = FlattenSensors(sn);
            lock (entry) entry.SensorKeys = values.Keys.Order(StringComparer.Ordinal).ToArray();
            entry.TempUnit = sn["TempUnit"]?.ToString() ?? "C";
            await _ctx!.DeviceDiscoveredAsync(BuildDescriptor(id, entry)).ConfigureAwait(false);
            await _ctx.StateChangedAsync(id, values.ToDictionary(kv => Capability.MakeId(kv.Key, CapabilityKinds.Measurement), kv => (object?)kv.Value)).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            _ctx!.Logger.LogWarning(ex, "Malformed Tasmota sensors discovery on {Topic}", msg.Topic);
        }
    }

    /// <summary>ENERGY.Power -> "energy_power", AM2301.Temperature -> "am2301_temperature".</summary>
    public static Dictionary<string, double> FlattenSensors(JsonObject sn)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (group, node) in sn)
        {
            if (SkipKeys.Contains(group) || node is not JsonObject obj) continue;
            foreach (var (key, value) in obj)
            {
                if (SkipKeys.Contains(key) || value is not JsonValue v || !v.TryGetValue<double>(out var d)) continue;
                result[HaDiscovery.Sanitize($"{group}_{key}")] = d;
            }
        }
        return result;
    }

    private Task OnSensorJsonAsync(string id, MqttMessage m)
    {
        Interlocked.Increment(ref _messages);
        try
        {
            if (JsonNode.Parse(m.PayloadText) is not JsonObject sn) return Task.CompletedTask;
            var values = FlattenSensors(sn);
            return _ctx!.StateChangedAsync(id, values.ToDictionary(kv => Capability.MakeId(kv.Key, CapabilityKinds.Measurement), kv => (object?)kv.Value)).AsTask();
        }
        catch (JsonException) { return Task.CompletedTask; }
    }

    private Task OnStatPowerAsync(string id, MqttMessage m)
    {
        // stat/<topic>/POWER or POWERn with plain ON/OFF payload.
        var key = m.Topic[(m.Topic.LastIndexOf('/') + 1)..];
        if (!key.StartsWith("POWER", StringComparison.Ordinal) || !_devices.TryGetValue(id, out var entry)) return Task.CompletedTask;
        Interlocked.Increment(ref _messages);
        var changes = ParseState(entry.Config, new JsonObject { [key] = m.PayloadText });
        return changes.Count == 0 ? Task.CompletedTask : _ctx!.StateChangedAsync(id, changes).AsTask();
    }

    private async Task OnStateJsonAsync(string id, MqttMessage m)
    {
        Interlocked.Increment(ref _messages);
        if (!_devices.TryGetValue(id, out var entry)) return;
        JsonObject j;
        try
        {
            if (JsonNode.Parse(m.PayloadText) is not JsonObject parsed) return;
            j = parsed;
        }
        catch (JsonException) { return; }
        var changes = ParseState(entry.Config, j);
        var diagnostics = ParseDiagnostics(j);
        if (diagnostics.Count > 0)
        {
            bool first;
            lock (entry)
            {
                first = !entry.HasDiagnostics;
                entry.HasDiagnostics = true;
            }
            // Wi-Fi signal and uptime become capabilities the first time the device reports them.
            if (first) await _ctx!.DeviceDiscoveredAsync(BuildDescriptor(id, entry)).ConfigureAwait(false);
            foreach (var (k, v) in diagnostics) changes[k] = v;
        }
        if (changes.Count > 0) await _ctx!.StateChangedAsync(id, changes).ConfigureAwait(false);
    }

    public const string WifiSignalId = "wifi_signal:measurement";
    public const string UptimeId = "uptime:measurement";

    /// <summary>Wi-Fi signal (dBm) and uptime (seconds) from a tele/STATE payload.</summary>
    public static Dictionary<string, object?> ParseDiagnostics(JsonObject j)
    {
        var result = new Dictionary<string, object?>();
        if (j["Wifi"] is JsonObject wifi && wifi["Signal"] is JsonValue sig && sig.TryGetValue<double>(out var dbm))
            result[WifiSignalId] = dbm;
        if (j["UptimeSec"] is JsonValue us && us.TryGetValue<double>(out var secs))
            result[UptimeId] = secs;
        else if (j["Uptime"]?.ToString() is { } up && TryParseUptime(up, out var parsed))
            result[UptimeId] = parsed;
        return result;
    }

    /// <summary>Tasmota uptime "1T02:03:04" (days T hh:mm:ss) to seconds.</summary>
    public static bool TryParseUptime(string s, out double seconds)
    {
        seconds = 0;
        var t = s.IndexOf('T');
        var days = 0;
        if (t > 0 && !int.TryParse(s[..t], NumberStyles.Integer, CultureInfo.InvariantCulture, out days)) return false;
        if (!TimeSpan.TryParseExact(s[(t + 1)..], @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var time)) return false;
        seconds = days * 86400 + time.TotalSeconds;
        return true;
    }

    public static Dictionary<string, object?> ParseState(TasmotaDevice cfg, JsonObject j)
    {
        var changes = new Dictionary<string, object?>();
        string? lightComponent = null;
        for (var i = 0; i < cfg.Relays.Length; i++)
        {
            if (cfg.Relays[i] is not (1 or 2)) continue;
            var component = ComponentFor(cfg, i);
            if (cfg.Relays[i] == 2) lightComponent ??= component;
            if (j[cfg.PowerKey(i + 1)]?.ToString() is { } p)
                changes[Capability.MakeId(component, CapabilityKinds.OnOff)] = p == "ON";
        }
        if (lightComponent is not null)
        {
            if (j["Dimmer"] is JsonValue d && d.TryGetValue<double>(out var dim))
                changes[Capability.MakeId(lightComponent, CapabilityKinds.Brightness)] = dim;
            if (j["CT"] is JsonValue ct && ct.TryGetValue<double>(out var mireds) && cfg.LightSubtype is 2 or 5)
                changes[Capability.MakeId(lightComponent, CapabilityKinds.ColorTemperature)] = mireds;
            if (cfg.LightSubtype >= 3 && j["Color"]?.ToString() is { } color && TryParseColor(color, out var rgb))
                changes[Capability.MakeId(lightComponent, CapabilityKinds.ColorRgb)] = rgb;
        }
        return changes;
    }

    private static bool TryParseColor(string s, out RgbColor rgb)
    {
        rgb = default;
        if (s.Contains(','))
        {
            var p = s.Split(',');
            if (p.Length < 3 || !byte.TryParse(p[0], out var r) || !byte.TryParse(p[1], out var g) || !byte.TryParse(p[2], out var b)) return false;
            rgb = new RgbColor(r, g, b);
            return true;
        }
        return s.Length >= 6 && Core.Engine.CapabilityValues.TryParseHex(s[..6], out rgb);
    }

    /// <summary>"relay"/"light" for a device with one output, else numbered by relay slot (relay3 = POWER3).</summary>
    public static string ComponentFor(TasmotaDevice cfg, int slot)
        => (cfg.Relays[slot] == 2 ? "light" : "relay") + (cfg.PowerCount == 1 ? "" : (slot + 1).ToString(CultureInfo.InvariantCulture));

    public async Task<CommandResult> ExecuteAsync(DeviceCommand command, DeviceDescriptor device, CancellationToken cancellationToken)
    {
        if (!_devices.TryGetValue(command.DeviceId, out var entry)) return CommandResult.Fail("unknown device");
        var cfg = entry.Config;
        var cap = device.FindCapability(command.CapabilityId)!;
        string cmd, payload;
        switch (cap.Kind)
        {
            case CapabilityKinds.OnOff:
                var slot = -1;
                for (var i = 0; i < cfg.Relays.Length && slot < 0; i++)
                    if (cfg.Relays[i] is 1 or 2 && ComponentFor(cfg, i) == cap.Component) slot = i;
                if (slot < 0) return CommandResult.Fail("unknown output");
                cmd = cfg.PowerKey(slot + 1);
                payload = command.Value is true ? "ON" : "OFF";
                break;
            case CapabilityKinds.Brightness:
                cmd = "Dimmer";
                payload = ((double)command.Value!).ToString("0", CultureInfo.InvariantCulture);
                break;
            case CapabilityKinds.ColorTemperature:
                cmd = "CT";
                payload = ((double)command.Value!).ToString("0", CultureInfo.InvariantCulture);
                break;
            case CapabilityKinds.ColorRgb:
                var c = (RgbColor)command.Value!;
                cmd = "Color";
                payload = $"{c.R},{c.G},{c.B}";
                break;
            default:
                return CommandResult.Fail("unsupported capability");
        }
        await mqtt.PublishAsync(cfg.CommandTopic(cmd), payload, false, cancellationToken).ConfigureAwait(false);
        return CommandResult.Ok;
    }

    public AdapterHealth GetHealth()
        => mqtt.IsConnected
            ? AdapterHealth.Healthy(_devices.Count, $"{Interlocked.Read(ref _messages)} messages")
            : new AdapterHealth(HealthStatus.Unhealthy, "MQTT broker disconnected", _devices.Count);

    private static DeviceDescriptor BuildDescriptor(string id, Entry entry)
    {
        var cfg = entry.Config;
        var caps = new List<Capability>();
        var meta = new Dictionary<string, string> { ["protocol"] = "tasmota", ["topic"] = cfg.Topic };
        if (cfg.Ip is not null) meta["ip"] = cfg.Ip;
        for (var i = 0; i < cfg.Relays.Length; i++)
        {
            if (cfg.Relays[i] is not (1 or 2)) continue;
            var component = ComponentFor(cfg, i);
            caps.Add(Capability.Create(component, CapabilityKinds.OnOff, true));
            if (cfg.FriendlyNames.Length > i && !string.IsNullOrEmpty(cfg.FriendlyNames[i])) meta["name." + component] = cfg.FriendlyNames[i];
            if (cfg.Relays[i] == 2)
            {
                if (cfg.LightSubtype >= 1) caps.Add(Capability.Create(component, CapabilityKinds.Brightness, true, "%", 0, 100));
                if (cfg.LightSubtype is 2 or 5) caps.Add(Capability.Create(component, CapabilityKinds.ColorTemperature, true, "mired", 153, 500));
                if (cfg.LightSubtype >= 3) caps.Add(Capability.Create(component, CapabilityKinds.ColorRgb, true));
            }
        }
        string[] sensorKeys;
        bool diagnostics;
        lock (entry)
        {
            sensorKeys = entry.SensorKeys;
            diagnostics = entry.HasDiagnostics;
        }
        foreach (var key in sensorKeys)
        {
            var leaf = key[(key.LastIndexOf('_') + 1)..];
            var unit = leaf.Equals("temperature", StringComparison.OrdinalIgnoreCase) ? "°" + entry.TempUnit
                : Units.FirstOrDefault(u => u.Key.Equals(leaf, StringComparison.OrdinalIgnoreCase)).Value;
            caps.Add(Capability.Create(key, CapabilityKinds.Measurement, false, string.IsNullOrEmpty(unit) ? null : unit, deviceClass: leaf));
        }
        if (diagnostics)
        {
            caps.Add(Capability.Create("wifi_signal", CapabilityKinds.Measurement, false, "dBm", deviceClass: "signal_strength"));
            caps.Add(Capability.Create("uptime", CapabilityKinds.Measurement, false, "s", deviceClass: "duration"));
        }
        return new DeviceDescriptor
        {
            Id = id,
            Name = cfg.Name,
            AdapterId = AdapterId,
            Manufacturer = "Tasmota",
            Model = cfg.Model,
            Firmware = cfg.Firmware,
            Capabilities = caps,
            Metadata = meta,
        };
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Entry(TasmotaDevice config)
    {
        public TasmotaDevice Config = config;
        public string[] SensorKeys = [];
        public string TempUnit = "C";
        public bool HasDiagnostics;
        public volatile bool Forgotten;
        public string? SubscribedKey;
        private List<IDisposable> _subs = [];

        public void SetSubscriptions(List<IDisposable> subs)
        {
            lock (this) _subs = subs;
        }

        public void Unsubscribe(bool resetKey = true)
        {
            List<IDisposable> old;
            lock (this) { old = _subs; _subs = []; if (resetKey) SubscribedKey = null; }
            foreach (var s in old) s.Dispose();
        }
    }
}
