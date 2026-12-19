using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeAutomation.Simulator;

public enum EsphomeComponentType { Light, Switch, Sensor, BinarySensor }

public enum EsphomeLightMode { Binary, Brightness, Rgb }

/// <summary>One entity in an ESPHome YAML config (a <c>light:</c>, <c>switch:</c>, <c>sensor:</c> or <c>binary_sensor:</c> item).</summary>
public sealed record EsphomeComponent
{
    public required EsphomeComponentType Type { get; init; }
    /// <summary>ESPHome object id (the name, snake_cased), used in topics.</summary>
    public required string ObjectId { get; init; }
    public required string Name { get; init; }
    /// <summary>ESPHome platform, e.g. gpio, dht, bh1750, esp32_rmt_led_strip, wifi_signal. Shown in logs.</summary>
    public string Platform { get; init; } = "template";
    public string? DeviceClass { get; init; }
    public string? Unit { get; init; }
    public int AccuracyDecimals { get; init; } = 1;
    public EsphomeLightMode LightMode { get; init; } = EsphomeLightMode.Rgb;
    public IReadOnlyList<string>? Effects { get; init; }
    public string? Icon { get; init; }
}

/// <summary>
/// Imitates any ESP32 running ESPHome with the <c>mqtt:</c> component, built from a list of components.
/// Topics, discovery payloads (abbreviated keys) and log lines follow ESPHome's own output, so the hub
/// cannot tell it apart from a real board.
/// </summary>
public sealed class EsphomeNode : SimulatedDevice
{
    private readonly Dictionary<string, EsphomeComponent> _components;
    private readonly Dictionary<string, LightState> _lights = new();
    private readonly Dictionary<string, bool> _switches = new();
    private readonly Dictionary<string, double> _sensors = new();
    private readonly Dictionary<string, bool> _binary = new();
    // The MQTT receive thread, the device pump and the world tick all touch the state dictionaries.
    private readonly object _sync = new();

    public EsphomeNode(string nodeName, string friendlyName, string mac, string board, IEnumerable<EsphomeComponent> components,
        string manufacturer = "espressif", string software = "esphome v" + EsphomeVersion)
    {
        Manufacturer = manufacturer;
        Software = software;
        NodeName = nodeName;
        FriendlyName = friendlyName;
        Mac = mac.ToUpperInvariant();
        Board = board;
        _components = components.ToDictionary(c => c.ObjectId);
        foreach (var c in _components.Values)
        {
            if (c.Type == EsphomeComponentType.Light) _lights[c.ObjectId] = new LightState();
            if (c.Type == EsphomeComponentType.Switch) _switches[c.ObjectId] = false;
            if (c.Type == EsphomeComponentType.BinarySensor) _binary[c.ObjectId] = false;
        }
    }

    public const string EsphomeVersion = "2026.11.0";
    public string NodeName { get; }
    public string FriendlyName { get; }
    public string Mac { get; }
    public string Board { get; }
    public string Manufacturer { get; }
    public string Software { get; }

    /// <summary>ESPHome's <c>esphome: area:</c>; published as the discovery device's suggested_area ("sa") so the hub can place it.</summary>
    public string? SuggestedArea { get; set; }

    /// <summary>Formats log lines (level, tag, message). Defaults to ESPHome's serial log format.</summary>
    public Func<char, string, string, string> LogFormat { get; set; } =
        (level, tag, message) => $"[{DateTime.Now:HH:mm:ss}][{level}][{tag}]: {message}";
    public IReadOnlyCollection<EsphomeComponent> Components => _components.Values;
    public override string ClientId => $"{NodeName}-{Mac.ToLowerInvariant()}";
    public string StatusTopic => $"{NodeName}/status";

    /// <summary>Raised when a light or switch changes state (by command or by a local button).</summary>
    public event Action<string>? OutputChanged;

    protected override (string Topic, string Payload) LastWill => (StatusTopic, "offline");

    protected override IEnumerable<string> CommandSubscriptions =>
        _components.Values.Where(c => c.Type is EsphomeComponentType.Light or EsphomeComponentType.Switch).Select(CommandTopic);

    public override IEnumerable<string> DiscoveryTopics => _components.Values.Select(ConfigTopic);

    public override IEnumerable<string> StateTopics => _components.Values.Select(StateTopic);

    /// <summary>True when this node (the firmware currently flashed) has the entity.</summary>
    public bool Has(string objectId) => _components.ContainsKey(objectId);

    private static string Domain(EsphomeComponent c) => c.Type switch
    {
        EsphomeComponentType.Light => "light",
        EsphomeComponentType.Switch => "switch",
        EsphomeComponentType.Sensor => "sensor",
        _ => "binary_sensor",
    };

    private string StateTopic(EsphomeComponent c) => $"{NodeName}/{Domain(c)}/{c.ObjectId}/state";
    private string CommandTopic(EsphomeComponent c) => $"{NodeName}/{Domain(c)}/{c.ObjectId}/command";
    private string ConfigTopic(EsphomeComponent c) => $"homeassistant/{Domain(c)}/{NodeName}/{c.ObjectId}/config";

    /// <summary>A copy of a light's state (null when the node has no such light).</summary>
    public LightState? Light(string objectId)
    {
        lock (_sync) return _lights.TryGetValue(objectId, out var l) ? l.Copy() : null;
    }

    public bool? Switch(string objectId)
    {
        lock (_sync) return _switches.TryGetValue(objectId, out var v) ? v : null;
    }

    public double? Sensor(string objectId)
    {
        lock (_sync) return _sensors.TryGetValue(objectId, out var v) ? v : null;
    }

    public bool? Binary(string objectId)
    {
        lock (_sync) return _binary.TryGetValue(objectId, out var v) ? v : null;
    }

    private string Log(char level, string tag, string message)
    {
        var line = LogFormat(level, tag, message);
        Print(line);
        return line;
    }

    protected override async Task AnnounceAsync()
    {
        Log('I', "mqtt", "Connected");
        var dev = new JsonObject
        {
            ["ids"] = Mac.ToLowerInvariant(),
            ["name"] = FriendlyName,
            ["sw"] = Software,
            ["mdl"] = Board,
            ["mf"] = Manufacturer,
            ["cns"] = new JsonArray(new JsonArray("mac", Mac.ToLowerInvariant())),
        };
        if (!string.IsNullOrWhiteSpace(SuggestedArea)) dev["sa"] = SuggestedArea;
        foreach (var c in _components.Values)
        {
            var cfg = new JsonObject
            {
                ["name"] = c.Name,
                ["stat_t"] = StateTopic(c),
                ["avty_t"] = StatusTopic,
                ["uniq_id"] = $"ESP{Domain(c)}{c.ObjectId}{Mac}",
                ["obj_id"] = c.ObjectId,
                ["dev"] = dev.DeepClone(),
            };
            if (c.Icon is not null) cfg["ic"] = c.Icon;
            if (c.DeviceClass is not null) cfg["dev_cla"] = c.DeviceClass;
            if (c.Unit is not null) cfg["unit_of_meas"] = c.Unit;
            if (c.Type == EsphomeComponentType.Sensor) cfg["stat_cla"] = "measurement";
            if (c.Type is EsphomeComponentType.Light or EsphomeComponentType.Switch) cfg["cmd_t"] = CommandTopic(c);
            if (c.Type == EsphomeComponentType.Light)
            {
                cfg["schema"] = "json";
                cfg["sup_clrm"] = c.LightMode switch
                {
                    EsphomeLightMode.Rgb => new JsonArray("rgb"),
                    EsphomeLightMode.Brightness => new JsonArray("brightness"),
                    _ => new JsonArray("onoff"),
                };
                cfg["brightness"] = c.LightMode != EsphomeLightMode.Binary;
                if (c.Effects is { Count: > 0 })
                {
                    cfg["effect"] = true;
                    cfg["fx_list"] = new JsonArray(c.Effects.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray());
                }
            }
            await PublishAsync(ConfigTopic(c), cfg.ToJsonString(), retain: true).ConfigureAwait(false);
        }
        Log('D', "mqtt", $"Sent discovery for {_components.Count} entities under 'homeassistant/'");
        await PublishAsync(StatusTopic, "online", retain: true).ConfigureAwait(false);
        foreach (var c in _components.Values)
        {
            switch (c.Type)
            {
                case EsphomeComponentType.Light: await PublishLightAsync(c).ConfigureAwait(false); break;
                case EsphomeComponentType.Switch: await PublishSwitchAsync(c).ConfigureAwait(false); break;
                case EsphomeComponentType.BinarySensor: await PublishAsync(StateTopic(c), Binary(c.ObjectId) == true ? "ON" : "OFF", retain: true).ConfigureAwait(false); break;
                case EsphomeComponentType.Sensor when Sensor(c.ObjectId) is { } v:
                    await PublishAsync(StateTopic(c), Format(c, v), retain: true).ConfigureAwait(false); break;
            }
        }
    }

    protected override async Task OnCommandAsync(string topic, string payload)
    {
        var c = _components.Values.FirstOrDefault(x => CommandTopic(x) == topic);
        if (c is null) return;
        if (c.Type == EsphomeComponentType.Switch)
        {
            bool? on;
            lock (_sync)
            {
                on = payload.Trim().ToUpperInvariant() switch { "ON" => true, "OFF" => false, "TOGGLE" => !_switches[c.ObjectId], _ => (bool?)null };
                if (on is null) return;
                _switches[c.ObjectId] = on.Value;
            }
            Log('D', "switch", $"'{c.Name}' Turning {(on.Value ? "ON" : "OFF")}.");
            await PublishSwitchAsync(c).ConfigureAwait(false);
            OutputChanged?.Invoke(c.ObjectId);
            return;
        }

        JsonObject? cmd;
        try { cmd = JsonNode.Parse(payload) as JsonObject; }
        catch (JsonException) { Log('W', "light", $"'{c.Name}' Invalid JSON command"); return; }
        if (cmd is null) return;
        var changes = new List<string>();
        lock (_sync)
        {
            var l = _lights[c.ObjectId];
            if (cmd["state"]?.ToString() is { } s) { l.On = s.Equals("ON", StringComparison.OrdinalIgnoreCase); changes.Add($"State: {(l.On ? "ON" : "OFF")}"); }
            if (cmd["brightness"] is JsonValue b && b.TryGetValue<int>(out var bri))
            {
                l.Brightness = Math.Clamp(bri, 0, 255);
                changes.Add($"Brightness: {l.Brightness * 100 / 255}%");
            }
            if (cmd["color"] is JsonObject col && c.LightMode == EsphomeLightMode.Rgb)
            {
                l.Color = (Channel(col, "r"), Channel(col, "g"), Channel(col, "b"));
                changes.Add($"Red: {l.Color.R * 100 / 255}%, Green: {l.Color.G * 100 / 255}%, Blue: {l.Color.B * 100 / 255}%");
            }
            if (cmd["effect"]?.ToString() is { } fx) { l.Effect = fx; changes.Add($"Effect: '{fx}'"); }
        }
        Log('D', "light", $"'{c.Name}' Setting:");
        foreach (var ch in changes) Log('D', "light", $"  {ch}");
        await PublishLightAsync(c).ConfigureAwait(false);
        OutputChanged?.Invoke(c.ObjectId);
    }

    private static int Channel(JsonObject col, string key)
        => col[key] is JsonValue v && v.TryGetValue<int>(out var i) ? Math.Clamp(i, 0, 255) : 0;

    private Task PublishSwitchAsync(EsphomeComponent c)
        => PublishAsync(StateTopic(c), Switch(c.ObjectId) == true ? "ON" : "OFF", retain: true);

    private Task PublishLightAsync(EsphomeComponent c)
    {
        var l = Light(c.ObjectId)!;
        var state = new JsonObject { ["state"] = l.On ? "ON" : "OFF" };
        if (c.LightMode != EsphomeLightMode.Binary) state["brightness"] = l.Brightness;
        if (c.LightMode == EsphomeLightMode.Rgb)
        {
            state["color_mode"] = "rgb";
            state["color"] = new JsonObject { ["r"] = l.Color.R, ["g"] = l.Color.G, ["b"] = l.Color.B };
        }
        if (c.Effects is { Count: > 0 }) state["effect"] = l.Effect;
        return PublishAsync(StateTopic(c), state.ToJsonString(), retain: true);
    }

    private static string Format(EsphomeComponent c, double v)
        => v.ToString("F" + c.AccuracyDecimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>Publishes a new sensor reading, as the sensor's update_interval fires.</summary>
    public Task SetSensorAsync(string objectId, double value)
    {
        if (!_components.TryGetValue(objectId, out var c) || c.Type != EsphomeComponentType.Sensor) return Task.CompletedTask;
        value = Math.Round(value, c.AccuracyDecimals);
        lock (_sync) _sensors[objectId] = value;
        if (!IsConnected) return Task.CompletedTask;
        Log('D', "sensor", $"'{c.Name}': Sending state {Format(c, value)} {c.Unit} with {c.AccuracyDecimals} decimals of accuracy");
        return PublishAsync(StateTopic(c), Format(c, value), retain: true);
    }

    /// <summary>Publishes a binary sensor change (only when it changed, like ESPHome).</summary>
    public Task SetBinaryAsync(string objectId, bool value)
    {
        if (!_components.TryGetValue(objectId, out var c) || c.Type != EsphomeComponentType.BinarySensor) return Task.CompletedTask;
        lock (_sync)
        {
            if (_binary[objectId] == value) return Task.CompletedTask;
            _binary[objectId] = value;
        }
        if (!IsConnected) return Task.CompletedTask;
        Log('D', "binary_sensor", $"'{c.Name}': Sending state {(value ? "ON" : "OFF")}");
        return PublishAsync(StateTopic(c), value ? "ON" : "OFF", retain: true);
    }

    /// <summary>A physical button wired to the board toggles its first light or switch (on_press: light.toggle).</summary>
    public async Task PressButtonAsync()
    {
        Log('D', "binary_sensor", "'Button': Sending state ON");
        var c = _components.Values.FirstOrDefault(x => x.Type is EsphomeComponentType.Light or EsphomeComponentType.Switch);
        if (c is null) return;
        if (c.Type == EsphomeComponentType.Light)
        {
            bool on;
            lock (_sync) on = _lights[c.ObjectId].On = !_lights[c.ObjectId].On;
            Log('D', "light", $"'{c.Name}' Toggled: State {(on ? "ON" : "OFF")}");
            await PublishLightAsync(c).ConfigureAwait(false);
        }
        else
        {
            bool on;
            lock (_sync) on = _switches[c.ObjectId] = !_switches[c.ObjectId];
            Log('D', "switch", $"'{c.Name}' Toggled: {(on ? "ON" : "OFF")}");
            await PublishSwitchAsync(c).ConfigureAwait(false);
        }
        OutputChanged?.Invoke(c.ObjectId);
    }

    public sealed class LightState
    {
        public bool On { get; set; }
        public int Brightness { get; set; } = 255;
        public (int R, int G, int B) Color { get; set; } = (255, 255, 255);
        public string Effect { get; set; } = "None";

        public LightState Copy() => new() { On = On, Brightness = Brightness, Color = Color, Effect = Effect };
    }
}
