using System.Globalization;
using System.Text.Json;
using HomeAutomation.Core.Model;

namespace HomeAutomation.Core.Engine;

/// <summary>Validates and normalises command values (which may arrive as JSON) for a capability kind.</summary>
public static class CapabilityValues
{
    public static bool TryNormalize(Capability capability, object? raw, out object? value, out string? error)
    {
        value = null;
        error = null;
        if (raw is JsonElement je) raw = FromJson(je);

        switch (capability.Kind)
        {
            case CapabilityKinds.OnOff:
            case CapabilityKinds.BinaryState:
                if (raw is bool b) { value = b; return true; }
                if (raw is string s)
                {
                    if (s.Equals("on", StringComparison.OrdinalIgnoreCase) || s == "true") { value = true; return true; }
                    if (s.Equals("off", StringComparison.OrdinalIgnoreCase) || s == "false") { value = false; return true; }
                    if (s.Equals("toggle", StringComparison.OrdinalIgnoreCase)) { value = "toggle"; return true; }
                }
                error = "expected true/false";
                return false;

            case CapabilityKinds.Brightness:
            case CapabilityKinds.ColorTemperature:
            case CapabilityKinds.Measurement:
                if (!TryDouble(raw, out var d)) { error = "expected a number"; return false; }
                if (capability.Min is { } min && d < min || capability.Max is { } max && d > max)
                {
                    error = $"value {d} outside {capability.Min}..{capability.Max}";
                    return false;
                }
                value = d;
                return true;

            case CapabilityKinds.ColorRgb:
                if (raw is RgbColor c) { value = c; return true; }
                if (raw is string hex && TryParseHex(hex, out c)) { value = c; return true; }
                if (raw is IReadOnlyDictionary<string, object?> map && TryByte(map, "r", out var r) && TryByte(map, "g", out var g) && TryByte(map, "b", out var bl))
                {
                    value = new RgbColor(r, g, bl);
                    return true;
                }
                error = "expected \"#rrggbb\" or {r,g,b}";
                return false;

            case CapabilityKinds.Effect:
                if (raw is string e && (capability.Options is null || capability.Options.Contains(e))) { value = e; return true; }
                error = "unknown effect";
                return false;

            default:
                error = $"unsupported capability kind {capability.Kind}";
                return false;
        }
    }

    public static bool TryParseHex(string s, out RgbColor color)
    {
        color = default;
        s = s.TrimStart('#');
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return false;
        color = new RgbColor((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    private static bool TryDouble(object? raw, out double d)
    {
        switch (raw)
        {
            case double x: d = x; return true;
            case int i: d = i; return true;
            case long l: d = l; return true;
            case float f: d = f; return true;
            case decimal m: d = (double)m; return true;
            case string s: return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d);
            default: d = 0; return false;
        }
    }

    private static bool TryByte(IReadOnlyDictionary<string, object?> map, string key, out byte b)
    {
        b = 0;
        if (!map.TryGetValue(key, out var raw) || !TryDouble(raw, out var d) || d < 0 || d > 255) return false;
        b = (byte)Math.Round(d);
        return true;
    }

    private static object? FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => FromJson(p.Value)) as IReadOnlyDictionary<string, object?>,
        _ => null,
    };
}
