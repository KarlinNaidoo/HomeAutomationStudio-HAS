namespace HomeAutomation.Gateway.Services;

public sealed class GatewayOptions
{
    public MqttSection Mqtt { get; set; } = new();
    public NatsSection Nats { get; set; } = new();
    /// <summary>Folder for automations and other local state.</summary>
    public string DataPath { get; set; } = "data";
    /// <summary>Base URL of the analytics service (history, energy). Empty disables history in the UI.</summary>
    public string? AnalyticsUrl { get; set; }
    public bool EnableMqttDiscoveryAdapter { get; set; } = true;
    public bool EnableTasmotaAdapter { get; set; } = true;

    public sealed class MqttSection
    {
        public string Host { get; set; } = "localhost";
        public int Port { get; set; } = 1883;
        public string? Username { get; set; }
        public string? Password { get; set; }
        public string DiscoveryPrefix { get; set; } = "homeassistant";
    }

    public sealed class NatsSection
    {
        /// <summary>Leave empty to disable the NATS bridge (single-process mode).</summary>
        public string? Url { get; set; }
        public string SubjectPrefix { get; set; } = "has";
    }
}
