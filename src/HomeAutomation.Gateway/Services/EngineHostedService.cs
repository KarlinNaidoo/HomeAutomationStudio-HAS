using HomeAutomation.Adapters.Mqtt;
using HomeAutomation.Core.Automation;
using HomeAutomation.Core.Engine;
using Microsoft.Extensions.Options;

namespace HomeAutomation.Gateway.Services;

/// <summary>Brings the engine up: MQTT connection, adapters, saved automations.</summary>
public sealed class EngineHostedService(
    HomeEngine engine,
    AutomationEngine automations,
    JsonAutomationStore store,
    MqttConnection mqtt,
    IOptions<GatewayOptions> options,
    ILogger<EngineHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var o = options.Value;
        automations.Load(await store.LoadAsync(cancellationToken));
        logger.LogInformation("Loaded {Count} automations", automations.Rules.Count);

        // Register adapters before connecting so their subscriptions are made in the first session.
        if (o.EnableMqttDiscoveryAdapter)
            await engine.AddAdapterAsync(new MqttDiscoveryAdapter(mqtt, o.Mqtt.DiscoveryPrefix, o.MqttStaleAfter), cancellationToken);
        if (o.EnableTasmotaAdapter)
            await engine.AddAdapterAsync(new TasmotaAdapter(mqtt), cancellationToken);

        await mqtt.StartAsync(TimeSpan.FromSeconds(3), cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Automations first: no rule may start commands on adapters that are being torn down.
        automations.Dispose();
        await engine.DisposeAsync();
        await mqtt.DisposeAsync();
    }
}
