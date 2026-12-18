using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeAutomation.Simulator;

/// <summary>
/// Imitates an ESP32 running ESPHome with an addressable RGB LED strip and the <c>mqtt:</c>
/// component (discovery enabled). Topics and abbreviated discovery keys match ESPHome's output.
/// </summary>
public sealed class EsphomeLedStrip(string nodeName = "led-strip", string mac = "A0B1C2D3E4F5") : SimulatedDevice
{
    public string NodeName { get; } = nodeName;
    public override string ClientId => $"{NodeName}-{mac.ToLowerInvariant()}";
    private string Status => $"{NodeName}/status";
    private string StateTopic => $"{NodeName}/light/led_strip/state";
    private string CommandTopic => $"{NodeName}/light/led_strip/command";
    private string WifiSignalTopic => $"{NodeName}/sensor/wifi_signal/state";

    public bool On { get; private set; }
    public int Brightness { get; private set; } = 255;
    public (int R, int G, int B) Color { get; private set; } = (255, 255, 255);
    public string Effect { get; private set; } = "None";

    protected override (string Topic, string Payload) LastWill => (Status, "offline");
    protected override IEnumerable<string> CommandSubscriptions => [CommandTopic];

    protected override async Task AnnounceAsync()
    {
        var dev = new JsonObject
        {
            ["ids"] = mac.ToLowerInvariant(),
            ["name"] = NodeName,
            ["sw"] = "esphome v2026.11.0 Dec 1 2026",
            ["mdl"] = "esp32-s3-devkitc-1",
            ["mf"] = "espressif",
        };
        var light = new JsonObject
        {
            ["name"] = "LED Strip",
            ["schema"] = "json",
            ["stat_t"] = StateTopic,
            ["cmd_t"] = CommandTopic,
            ["avty_t"] = Status,
            ["uniq_id"] = $"ESPlightled_strip{mac}",
            ["sup_clrm"] = new JsonArray("rgb"),
            ["brightness"] = true,
            ["effect"] = true,
            ["fx_list"] = new JsonArray("None", "Rainbow", "Color Wipe", "Twinkle"),
            ["dev"] = dev,
        };
        var wifi = new JsonObject
        {
            ["name"] = "WiFi Signal",
            ["stat_t"] = WifiSignalTopic,
            ["avty_t"] = Status,
            ["unit_of_meas"] = "dBm",
            ["dev_cla"] = "signal_strength",
            ["uniq_id"] = $"ESPsensorwifi_signal{mac}",
            ["dev"] = dev.DeepClone(),
        };
        await PublishAsync($"homeassistant/light/{NodeName}/led_strip/config", light.ToJsonString(), retain: true).ConfigureAwait(false);
        await PublishAsync($"homeassistant/sensor/{NodeName}/wifi_signal/config", wifi.ToJsonString(), retain: true).ConfigureAwait(false);
        await PublishAsync(Status, "online", retain: true).ConfigureAwait(false);
        await PublishStateAsync().ConfigureAwait(false);
        await PublishAsync(WifiSignalTopic, "-58", retain: true).ConfigureAwait(false);
    }

    protected override async Task OnCommandAsync(string topic, string payload)
    {
        if (topic != CommandTopic) return;
        JsonObject? cmd;
        try { cmd = JsonNode.Parse(payload) as JsonObject; }
        catch (JsonException) { return; }
        if (cmd is null) return;
        if (cmd["state"]?.ToString() is { } s) On = s == "ON";
        if (cmd["brightness"] is JsonValue b) Brightness = Math.Clamp(b.GetValue<int>(), 0, 255);
        if (cmd["color"] is JsonObject c)
            Color = (c["r"]!.GetValue<int>(), c["g"]!.GetValue<int>(), c["b"]!.GetValue<int>());
        if (cmd["effect"]?.ToString() is { } fx) Effect = fx;
        await PublishStateAsync().ConfigureAwait(false);
    }

    private Task PublishStateAsync()
    {
        var state = new JsonObject
        {
            ["state"] = On ? "ON" : "OFF",
            ["brightness"] = Brightness,
            ["color_mode"] = "rgb",
            ["color"] = new JsonObject { ["r"] = Color.R, ["g"] = Color.G, ["b"] = Color.B },
            ["effect"] = Effect,
        };
        return PublishAsync(StateTopic, state.ToJsonString(), retain: true);
    }

    public Task SetWifiSignalAsync(int dbm) => PublishAsync(WifiSignalTopic, dbm.ToString(System.Globalization.CultureInfo.InvariantCulture), retain: true);

    /// <summary>Simulates someone pressing the physical button wired to the strip.</summary>
    public Task PressButtonAsync()
    {
        On = !On;
        return PublishStateAsync();
    }
}
