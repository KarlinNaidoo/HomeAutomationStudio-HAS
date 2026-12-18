using System.Globalization;
using System.Text.Json.Nodes;

namespace HomeAutomation.Simulator;

/// <summary>Imitates an ESP32-C6 ESPHome sensor node with a temperature sensor and a PIR motion sensor.</summary>
public sealed class EsphomeSensorNode(string nodeName = "hallway-sensor", string mac = "C6C6C6000001") : SimulatedDevice
{
    public string NodeName { get; } = nodeName;
    public override string ClientId => $"{NodeName}-{mac.ToLowerInvariant()}";
    private string Status => $"{NodeName}/status";
    private string TempTopic => $"{NodeName}/sensor/temperature/state";
    private string MotionTopic => $"{NodeName}/binary_sensor/motion/state";

    protected override (string Topic, string Payload) LastWill => (Status, "offline");
    protected override IEnumerable<string> CommandSubscriptions => [];

    protected override async Task AnnounceAsync()
    {
        var dev = new JsonObject { ["ids"] = mac.ToLowerInvariant(), ["name"] = NodeName, ["sw"] = "esphome v2026.11.0", ["mdl"] = "esp32-c6-devkitc-1", ["mf"] = "espressif" };
        await PublishAsync($"homeassistant/sensor/{NodeName}/temperature/config", new JsonObject
        {
            ["name"] = "Temperature", ["stat_t"] = TempTopic, ["avty_t"] = Status, ["unit_of_meas"] = "°C",
            ["dev_cla"] = "temperature", ["uniq_id"] = $"ESPsensortemperature{mac}", ["dev"] = dev,
        }.ToJsonString(), retain: true).ConfigureAwait(false);
        await PublishAsync($"homeassistant/binary_sensor/{NodeName}/motion/config", new JsonObject
        {
            ["name"] = "Motion", ["stat_t"] = MotionTopic, ["avty_t"] = Status, ["dev_cla"] = "motion",
            ["uniq_id"] = $"ESPbinary_sensormotion{mac}", ["dev"] = dev.DeepClone(),
        }.ToJsonString(), retain: true).ConfigureAwait(false);
        await PublishAsync(Status, "online", retain: true).ConfigureAwait(false);
        await SetTemperatureAsync(21.5).ConfigureAwait(false);
        await SetMotionAsync(false).ConfigureAwait(false);
    }

    protected override Task OnCommandAsync(string topic, string payload) => Task.CompletedTask;

    public Task SetTemperatureAsync(double c) => PublishAsync(TempTopic, c.ToString("0.0", CultureInfo.InvariantCulture), retain: true);
    public Task SetMotionAsync(bool detected) => PublishAsync(MotionTopic, detected ? "ON" : "OFF", retain: true);
}
