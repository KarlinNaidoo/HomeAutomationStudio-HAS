using HomeAutomation.Adapters.Mqtt;
using HomeAutomation.Core.Automation;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;
using HomeAutomation.Core.Model;

namespace HomeAutomation.Tests.Infrastructure;

/// <summary>Broker + core engine + both MQTT adapters, wired exactly like the gateway does it.</summary>
public sealed class EngineHarness : IAsyncDisposable
{
    public required TestBroker Broker { get; init; }
    public required InMemoryEventBus Bus { get; init; }
    public required DeviceRegistry Registry { get; init; }
    public required HomeEngine Engine { get; init; }
    public required AutomationEngine Automations { get; init; }
    public required MqttConnection Mqtt { get; init; }

    public static async Task<EngineHarness> StartAsync()
    {
        var broker = await TestBroker.StartAsync();
        var bus = new InMemoryEventBus();
        var registry = new DeviceRegistry(bus);
        var engine = new HomeEngine(bus, registry);
        var automations = new AutomationEngine(engine);
        var mqtt = new MqttConnection(new MqttConnectionOptions { Host = "127.0.0.1", Port = broker.Port, ClientId = "test-core-" + Guid.NewGuid().ToString("N")[..6], MaxReconnectDelay = TimeSpan.FromMilliseconds(500) });
        await engine.AddAdapterAsync(new MqttDiscoveryAdapter(mqtt));
        await engine.AddAdapterAsync(new TasmotaAdapter(mqtt));
        await mqtt.StartAsync(TimeSpan.FromSeconds(5));
        return new EngineHarness { Broker = broker, Bus = bus, Registry = registry, Engine = engine, Automations = automations, Mqtt = mqtt };
    }

    public object? StateOf(string deviceId, string capabilityId)
        => Registry.Get(deviceId)?.State.GetValueOrDefault(capabilityId);

    public Task<CommandResult> SendAsync(string deviceId, string capabilityId, object? value)
        => Engine.ExecuteAsync(new DeviceCommand(deviceId, capabilityId, value), "test");

    public async ValueTask DisposeAsync()
    {
        Automations.Dispose();
        await Engine.DisposeAsync();
        await Mqtt.DisposeAsync();
        Bus.Dispose();
        await Broker.DisposeAsync();
    }
}
