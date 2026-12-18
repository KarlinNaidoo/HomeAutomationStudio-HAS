using System.Text.Json;
using System.Text.Json.Serialization;
using HomeAutomation.Core.Engine;

namespace HomeAutomation.Core.Model;

/// <summary>Serialises colours as "#rrggbb" so every client (UI, analytics, scripts) sees one format.</summary>
public sealed class RgbColorJsonConverter : JsonConverter<RgbColor>
{
    public override RgbColor Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.GetString() is { } s && CapabilityValues.TryParseHex(s, out var c) ? c : throw new JsonException("expected #rrggbb");

    public override void Write(Utf8JsonWriter writer, RgbColor value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());
}
