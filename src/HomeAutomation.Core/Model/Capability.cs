namespace HomeAutomation.Core.Model;

/// <summary>Well-known capability kinds. Adapters map protocol-specific features onto these.</summary>
public static class CapabilityKinds
{
    /// <summary>Boolean on/off (relay, light power). Value: bool.</summary>
    public const string OnOff = "on_off";
    /// <summary>Brightness in percent 0..100. Value: double.</summary>
    public const string Brightness = "brightness";
    /// <summary>RGB colour. Value: <see cref="RgbColor"/>.</summary>
    public const string ColorRgb = "color_rgb";
    /// <summary>Colour temperature in mireds. Value: double.</summary>
    public const string ColorTemperature = "color_temp";
    /// <summary>Named light effect. Value: string.</summary>
    public const string Effect = "effect";
    /// <summary>Numeric measurement (temperature, power, energy...). Value: double.</summary>
    public const string Measurement = "measurement";
    /// <summary>Read-only boolean state (motion, contact...). Value: bool.</summary>
    public const string BinaryState = "binary_state";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        OnOff, Brightness, ColorRgb, ColorTemperature, Effect, Measurement, BinaryState,
    };
}

/// <summary>
/// One controllable or observable feature of a device.
/// <para><see cref="Id"/> is unique per device and is formed as <c>component:kind</c>,
/// where component is the device's logical part (e.g. "relay1", "led_strip", "power").</para>
/// </summary>
public sealed record Capability(
    string Id,
    string Kind,
    string Component,
    bool Writable,
    string? Unit = null,
    double? Min = null,
    double? Max = null,
    string? DeviceClass = null,
    IReadOnlyList<string>? Options = null)
{
    public static string MakeId(string component, string kind) => $"{component}:{kind}";

    public static Capability Create(string component, string kind, bool writable, string? unit = null,
        double? min = null, double? max = null, string? deviceClass = null, IReadOnlyList<string>? options = null)
        => new(MakeId(component, kind), kind, component, writable, unit, min, max, deviceClass, options);
}

[System.Text.Json.Serialization.JsonConverter(typeof(RgbColorJsonConverter))]
public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public override string ToString() => $"#{R:x2}{G:x2}{B:x2}";
}
