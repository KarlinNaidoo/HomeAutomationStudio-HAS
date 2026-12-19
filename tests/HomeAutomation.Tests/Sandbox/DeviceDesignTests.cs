extern alias sandbox;
using sandbox::HomeAutomation.Sandbox.World;

namespace HomeAutomation.Tests.Sandbox;

public class DeviceDesignTests
{
    private static DeviceConfig Device(string board, params PartConfig[] parts) => new()
    {
        Id = "d", Name = "Test Node", RoomId = "r", Mac = "AABBCCDDEEFF", Board = board,
        Firmware = Catalog.Board(board)!.Firmwares[0], Parts = [.. parts], SupplyMa = 2000,
    };

    private static PartConfig Part(string id, string part, params (string Role, string Pin)[] pins)
        => new() { Id = id, Part = part, Name = id, Pins = pins.ToDictionary(p => p.Role, p => p.Pin) };

    private static IEnumerable<string> Errors(DeviceConfig d) => DeviceDesign.Validate(d).Where(i => i.Level == "error").Select(i => i.Message);

    [Fact]
    public void Clean_design_has_no_errors()
    {
        var d = Device("esp32-c6",
            Part("climate", "sht40", ("sda", "GPIO6"), ("scl", "GPIO7")),
            Part("light", "bh1750", ("sda", "GPIO6"), ("scl", "GPIO7")),
            Part("motion", "am312", ("out", "GPIO5")));
        Assert.Empty(Errors(d));
    }

    [Fact]
    public void Flash_pins_are_rejected()
        => Assert.Contains(Errors(Device("esp32-devkit", Part("t", "dht22", ("data", "GPIO6")))), m => m.Contains("flash"));

    [Fact]
    public void Adc2_cannot_be_used_with_wifi()
        => Assert.Contains(Errors(Device("esp32-devkit", Part("soil", "soil", ("aout", "GPIO25")))), m => m.Contains("ADC2"));

    [Fact]
    public void Adc1_pin_is_fine_for_analog()
        => Assert.Empty(Errors(Device("esp32-devkit", Part("soil", "soil", ("aout", "GPIO34")))));

    [Fact]
    public void Raspberry_pi_has_no_analog_inputs()
        => Assert.Contains(Errors(Device("rpi-zero2w", Part("soil", "soil", ("aout", "GPIO17")))), m => m.Contains("ADS1115"));

    [Fact]
    public void Input_only_pins_cannot_drive_outputs()
        => Assert.Contains(Errors(Device("esp32-devkit", Part("relay", "relay", ("in", "GPIO35")))), m => m.Contains("input only"));

    [Fact]
    public void Same_i2c_address_twice_is_an_error()
        => Assert.Contains(Errors(Device("esp32-c6",
            Part("a", "sht40", ("sda", "GPIO6"), ("scl", "GPIO7")),
            Part("b", "sht40", ("sda", "GPIO6"), ("scl", "GPIO7")))), m => m.Contains("0x44"));

    [Fact]
    public void Two_parts_on_one_gpio_is_an_error_but_one_wire_buses_can_share()
    {
        Assert.Contains(Errors(Device("esp32-c6", Part("a", "dht22", ("data", "GPIO4")), Part("b", "reed", ("in", "GPIO4")))), m => m.Contains("GPIO4 is wired to"));
        Assert.Empty(Errors(Device("esp32-c6", Part("a", "ds18b20", ("data", "GPIO4")), Part("b", "ds18b20", ("data", "GPIO4")))));
    }

    [Fact]
    public void Led_strip_beyond_the_supply_warns_about_brownout()
    {
        var d = Device("esp32-s3", Part("strip", "ws2812b", ("data", "GPIO16")));
        d.Parts[0].Options["leds"] = 60;
        var power = DeviceDesign.Power(d);
        Assert.True(power.PeakMa > 3600);
        Assert.Contains(DeviceDesign.Validate(d), i => i.Level == "warning" && i.Message.Contains("at full white"));
        Assert.Contains(DeviceDesign.Validate(d), i => i.Message.Contains("level shifter"));
    }

    [Fact]
    public void Firmware_must_suit_the_board()
    {
        var d = Device("rpi-4");
        d.Firmware = "esphome";
        Assert.Contains(Errors(d), m => m.Contains("can't run ESPHome"));
    }

    [Fact]
    public void Generated_esphome_yaml_matches_the_wiring()
    {
        var d = Device("esp32-c6",
            Part("climate", "dht22", ("data", "GPIO3")),
            Part("pipe", "ds18b20", ("data", "GPIO4")),
            Part("light", "bh1750", ("sda", "GPIO6"), ("scl", "GPIO7")),
            Part("strip", "ws2812b", ("data", "GPIO10")));
        var yaml = DeviceDesign.FirmwareConfig(d, new NetworkConfig());
        Assert.Contains("name: test-node", yaml);
        Assert.Contains("board: esp32-c6-devkitc-1", yaml);
        Assert.Contains("platform: dht\n    model: AM2302\n    pin: GPIO3", yaml);
        Assert.Contains("one_wire:\n  - platform: gpio\n    pin: GPIO4", yaml);
        Assert.Contains("i2c:\n  sda: GPIO6\n  scl: GPIO7", yaml);
        Assert.Contains("platform: esp32_rmt_led_strip", yaml);
        Assert.Contains("discovery: true", yaml);
        Assert.Contains("esp32_improv:", yaml);
    }

    [Fact]
    public void Entities_follow_esphome_naming()
    {
        var d = Device("esp32-c6", Part("climate", "dht22", ("data", "GPIO3")), Part("motion", "am312", ("out", "GPIO5")));
        d.Parts[0].Name = "Study";
        d.Parts[1].Name = "Study Motion";
        var e = DeviceDesign.Entities(d);
        // ESPHome derives the MQTT object id from the entity name; the sandbox keeps its own key for readings.
        Assert.Equal(["study_temperature", "study_humidity", "study_motion"], e.Select(x => x.ObjectId));
        Assert.Equal(["climate_temperature", "climate_humidity", "motion"], e.Select(x => x.Key));
        Assert.Equal(["Study Temperature", "Study Humidity", "Study Motion"], e.Select(x => x.Name));
    }
}
