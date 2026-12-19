using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeAutomation.Adapters.Mqtt;

/// <summary>
/// Parsed Home-Assistant-style MQTT discovery entity. This is the format ESPHome (with the
/// <c>mqtt:</c> component), Tasmota (SetOption19), Zigbee2MQTT and many others publish.
/// </summary>
public sealed record DiscoveredEntity
{
    public required string Component { get; init; }   // light, switch, sensor, binary_sensor
    public required string ObjectId { get; init; }
    public required string DeviceKey { get; init; }
    public required string UniqueId { get; init; }
    public string? Name { get; init; }
    public string? StateTopic { get; init; }
    public string? CommandTopic { get; init; }
    public IReadOnlyList<(string Topic, string Online, string Offline)> Availability { get; init; } = [];
    public string PayloadOn { get; init; } = "ON";
    public string PayloadOff { get; init; } = "OFF";
    public string? StateOn { get; init; }
    public string? StateOff { get; init; }
    public bool JsonSchema { get; init; }
    public bool Brightness { get; init; }
    public double BrightnessScale { get; init; } = 255;
    public bool Rgb { get; init; }
    public bool ColorTemp { get; init; }
    public double MinMireds { get; init; } = 153;
    public double MaxMireds { get; init; } = 500;
    public IReadOnlyList<string>? Effects { get; init; }
    public string? Unit { get; init; }
    public string? DeviceClass { get; init; }
    public string? ValueJsonPath { get; init; }
    public string? DeviceName { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? Firmware { get; init; }
    /// <summary>The room or area the device says it is in (<c>device.suggested_area</c>).</summary>
    public string? SuggestedArea { get; init; }
}

public static partial class HaDiscovery
{
    public static readonly IReadOnlySet<string> SupportedComponents = new HashSet<string> { "light", "switch", "sensor", "binary_sensor" };

    // Subset of the official abbreviation table relevant to supported components.
    private static readonly Dictionary<string, string> Abbreviations = new()
    {
        ["avty"] = "availability", ["avty_t"] = "availability_topic", ["pl_avail"] = "payload_available",
        ["pl_not_avail"] = "payload_not_available", ["t"] = "topic",
        ["stat_t"] = "state_topic", ["cmd_t"] = "command_topic", ["uniq_id"] = "unique_id", ["obj_id"] = "object_id",
        ["dev"] = "device", ["ids"] = "identifiers", ["mf"] = "manufacturer", ["mdl"] = "model", ["sw"] = "sw_version", ["sa"] = "suggested_area",
        ["unit_of_meas"] = "unit_of_measurement", ["dev_cla"] = "device_class", ["val_tpl"] = "value_template",
        ["pl_on"] = "payload_on", ["pl_off"] = "payload_off", ["stat_on"] = "state_on", ["stat_off"] = "state_off",
        ["bri"] = "brightness", ["bri_scl"] = "brightness_scale", ["sup_clrm"] = "supported_color_modes",
        ["clrm"] = "color_mode", ["fx_list"] = "effect_list", ["min_mirs"] = "min_mireds", ["max_mirs"] = "max_mireds",
        ["schema"] = "schema",
    };

    /// <summary>Parses topic + payload. Returns null for unsupported or malformed configs.</summary>
    public static DiscoveredEntity? Parse(string prefix, string topic, string payload) => Parse(prefix, topic, payload, out _);

    /// <summary>As <see cref="Parse(string,string,string)"/>; <paramref name="rejectedTopic"/> names the first topic in the
    /// payload that was refused (wildcard, NUL or empty), so the caller can tell the user why the entity was ignored.</summary>
    public static DiscoveredEntity? Parse(string prefix, string topic, string payload, out string? rejectedTopic)
    {
        rejectedTopic = null;
        // <prefix>/<component>/[<node_id>/]<object_id>/config
        var parts = topic.Split('/');
        var p = prefix.Split('/').Length;
        if (parts.Length < p + 3 || parts.Length > p + 4 || parts[^1] != "config") return null;
        var component = parts[p];
        if (!SupportedComponents.Contains(component)) return null;
        var nodeId = parts.Length == p + 4 ? parts[p + 1] : null;
        var objectId = parts[^2];

        JsonObject cfg;
        try { cfg = Expand(JsonNode.Parse(payload) as JsonObject ?? throw new JsonException()); }
        catch (JsonException) { return null; }

        var baseTopic = Str(cfg, "~");
        // Topics come from an untrusted payload: a wildcard would subscribe us to unrelated traffic (or all of it).
        string? invalidTopic = null;
        string? Checked(string? t)
        {
            if (t is not null && !MqttTopic.IsValidTopic(t)) invalidTopic ??= t;
            return t;
        }
        string? Topic(string key)
        {
            var v = Str(cfg, key);
            if (v is null || baseTopic is null) return Checked(v);
            if (v.StartsWith('~')) return Checked(baseTopic + v[1..]);
            if (v.EndsWith('~')) return Checked(v[..^1] + baseTopic);
            return Checked(v);
        }

        var dev = cfg["device"] as JsonObject;
        var ids = dev?["identifiers"];
        var deviceKey = ids switch
        {
            JsonArray arr when arr.Count > 0 => arr[0]?.ToString(),
            JsonValue v => v.ToString(),
            _ => null,
        } ?? nodeId ?? Str(cfg, "unique_id") ?? objectId;

        var availability = new List<(string, string, string)>();
        var defOn = Str(cfg, "payload_available") ?? "online";
        var defOff = Str(cfg, "payload_not_available") ?? "offline";
        if (Topic("availability_topic") is { } at) availability.Add((at, defOn, defOff));
        if (cfg["availability"] is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                if (Str(item, "topic") is not { } t) continue;
                if (baseTopic is not null && t.StartsWith('~')) t = baseTopic + t[1..];
                Checked(t);
                availability.Add((t, Str(item, "payload_available") ?? defOn, Str(item, "payload_not_available") ?? defOff));
            }
        }

        var stateTopic = Topic("state_topic");
        var commandTopic = Topic("command_topic");
        if (invalidTopic is not null)
        {
            rejectedTopic = invalidTopic;
            return null;
        }

        var colorModes = (cfg["supported_color_modes"] as JsonArray)?.Select(n => n?.ToString()).ToHashSet() ?? [];
        var jsonSchema = Str(cfg, "schema") == "json";
        var brightness = cfg["brightness"] is JsonValue bv && bv.TryGetValue<bool>(out var bb) && bb
                         || colorModes.Overlaps(["brightness", "rgb", "rgbw", "rgbww", "hs", "xy", "color_temp"]);
        // Legacy JSON-schema flags.
        var rgb = colorModes.Overlaps(["rgb", "rgbw", "rgbww", "hs", "xy"]) || Bool(cfg, "rgb");
        var ct = colorModes.Contains("color_temp") || Bool(cfg, "color_temp");

        return new DiscoveredEntity
        {
            Component = component,
            ObjectId = Sanitize(objectId),
            DeviceKey = Sanitize(deviceKey),
            UniqueId = Str(cfg, "unique_id") ?? $"{deviceKey}_{objectId}",
            Name = Str(cfg, "name"),
            StateTopic = stateTopic,
            CommandTopic = commandTopic,
            Availability = availability,
            PayloadOn = Str(cfg, "payload_on") ?? (component == "binary_sensor" ? "ON" : "ON"),
            PayloadOff = Str(cfg, "payload_off") ?? "OFF",
            StateOn = Str(cfg, "state_on"),
            StateOff = Str(cfg, "state_off"),
            JsonSchema = jsonSchema,
            Brightness = component == "light" && brightness,
            BrightnessScale = Num(cfg, "brightness_scale") ?? 255,
            Rgb = component == "light" && rgb,
            ColorTemp = component == "light" && ct,
            MinMireds = Num(cfg, "min_mireds") ?? 153,
            MaxMireds = Num(cfg, "max_mireds") ?? 500,
            Effects = Bool(cfg, "effect") || cfg["effect_list"] is JsonArray
                ? (cfg["effect_list"] as JsonArray)?.Select(n => n!.ToString()).ToArray()
                : null,
            Unit = Str(cfg, "unit_of_measurement"),
            DeviceClass = Str(cfg, "device_class"),
            ValueJsonPath = ParseValueTemplate(Str(cfg, "value_template")),
            DeviceName = dev is null ? null : Str(dev, "name"),
            Manufacturer = dev is null ? null : Str(dev, "manufacturer"),
            Model = dev is null ? null : Str(dev, "model"),
            Firmware = dev is null ? null : Str(dev, "sw_version"),
            SuggestedArea = dev is null ? null : Str(dev, "suggested_area"),
        };
    }

    /// <summary>Supports the common <c>{{ value_json.a.b }}</c> template form; returns "a.b".</summary>
    public static string? ParseValueTemplate(string? template)
    {
        if (template is null) return null;
        var m = ValueJsonRegex().Match(template);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string? ExtractValue(string payload, string? jsonPath)
    {
        if (jsonPath is null) return payload;
        try
        {
            JsonNode? node = JsonNode.Parse(payload);
            foreach (var seg in jsonPath.Split('.'))
                node = (node as JsonObject)?[seg];
            return node switch
            {
                null => null,
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                _ => node.ToJsonString(),
            };
        }
        catch (JsonException) { return null; }
    }

    public static bool TryParseNumber(string? s, out double d)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && double.IsFinite(d);

    public static string Sanitize(string s)
    {
        var chars = s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        return new string(chars);
    }

    private static JsonObject Expand(JsonObject obj)
    {
        var result = new JsonObject();
        foreach (var (key, value) in obj.ToList())
        {
            var full = Abbreviations.GetValueOrDefault(key, key);
            var clone = value?.DeepClone();
            if (clone is JsonObject child) clone = Expand(child);
            else if (clone is JsonArray arr)
            {
                var newArr = new JsonArray();
                foreach (var item in arr) newArr.Add(item is JsonObject o ? Expand(o) : item?.DeepClone());
                clone = newArr;
            }
            result[full] = clone;
        }
        return result;
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v ? v.ToString() : null;
    private static double? Num(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    private static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    [GeneratedRegex(@"^\{\{\s*value_json\.([A-Za-z0-9_.]+)\s*\}\}$")]
    private static partial Regex ValueJsonRegex();
}
