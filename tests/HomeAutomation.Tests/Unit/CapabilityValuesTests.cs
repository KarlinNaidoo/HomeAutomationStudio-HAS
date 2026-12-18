using System.Text.Json;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Model;

namespace HomeAutomation.Tests.Unit;

public class CapabilityValuesTests
{
    private static readonly Capability Bri = Capability.Create("l", CapabilityKinds.Brightness, true, "%", 0, 100);
    private static readonly Capability Power = Capability.Create("l", CapabilityKinds.OnOff, true);
    private static readonly Capability Color = Capability.Create("l", CapabilityKinds.ColorRgb, true);

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"on\"", true)]
    [InlineData("\"OFF\"", false)]
    public void OnOff_accepts_bool_and_on_off_strings(string json, bool expected)
    {
        Assert.True(CapabilityValues.TryNormalize(Power, JsonDocument.Parse(json).RootElement, out var v, out _));
        Assert.Equal(expected, v);
    }

    [Fact]
    public void Brightness_is_range_checked()
    {
        Assert.True(CapabilityValues.TryNormalize(Bri, 55, out var v, out _));
        Assert.Equal(55.0, v);
        Assert.False(CapabilityValues.TryNormalize(Bri, 150, out _, out var err));
        Assert.Contains("outside", err);
        Assert.False(CapabilityValues.TryNormalize(Bri, "bright", out _, out _));
    }

    [Theory]
    [InlineData("\"#ff8000\"")]
    [InlineData("\"ff8000\"")]
    [InlineData("{\"r\":255,\"g\":128,\"b\":0}")]
    public void Colour_accepts_hex_or_object(string json)
    {
        Assert.True(CapabilityValues.TryNormalize(Color, JsonDocument.Parse(json).RootElement, out var v, out _));
        Assert.Equal(new RgbColor(255, 128, 0), v);
    }

    [Fact]
    public void Colour_rejects_out_of_range_components()
        => Assert.False(CapabilityValues.TryNormalize(Color, JsonDocument.Parse("{\"r\":300,\"g\":0,\"b\":0}").RootElement, out _, out _));

    [Fact]
    public void Colour_serialises_as_hex()
        => Assert.Equal("\"#0a0b0c\"", JsonSerializer.Serialize(new RgbColor(10, 11, 12)));
}
