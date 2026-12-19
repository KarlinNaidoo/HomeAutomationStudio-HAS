using System.Text;
using HomeAutomation.Adapters.Mqtt;
using HomeAutomation.Core.Adapters;
using HomeAutomation.Core.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeAutomation.Tests.Infrastructure;

/// <summary>In-memory stand-in for the MQTT connection: records subscriptions and publishes, delivers messages on demand.</summary>
public sealed class FakeMqtt : IMqttConnection
{
    private readonly List<Sub> _subs = [];
    public readonly List<(string Topic, string Payload)> Published = [];
    public bool IsConnected => true;

    public IReadOnlyList<string> Filters { get { lock (_subs) return _subs.Select(s => s.Filter).ToList(); } }

    public Task<IDisposable> SubscribeAsync(string topicFilter, Func<MqttMessage, Task> handler, CancellationToken ct = default)
    {
        var sub = new Sub(this, topicFilter, handler);
        lock (_subs) _subs.Add(sub);
        return Task.FromResult<IDisposable>(sub);
    }

    public Task PublishAsync(string topic, string payload, bool retain = false, CancellationToken ct = default)
    {
        lock (Published) Published.Add((topic, payload));
        return Task.CompletedTask;
    }

    public async Task DeliverAsync(string topic, string payload, bool retained = false)
    {
        Sub[] subs;
        lock (_subs) subs = _subs.Where(s => MqttTopic.Matches(s.Filter, topic)).ToArray();
        var msg = new MqttMessage(topic, Encoding.UTF8.GetBytes(payload), retained);
        foreach (var s in subs) await s.Handler(msg);
    }

    private sealed class Sub(FakeMqtt owner, string filter, Func<MqttMessage, Task> handler) : IDisposable
    {
        public string Filter { get; } = filter;
        public Func<MqttMessage, Task> Handler { get; } = handler;
        public void Dispose() { lock (owner._subs) owner._subs.Remove(this); }
    }
}

/// <summary>Records what an adapter reports.</summary>
public sealed class RecordingContext : IAdapterContext
{
    public ILogger Logger => NullLogger.Instance;
    public readonly List<DeviceDescriptor> Discovered = [];
    public readonly List<string> Removed = [];
    public readonly List<(string DeviceId, IReadOnlyDictionary<string, object?> Changes)> States = [];
    public readonly List<(string DeviceId, bool Online)> Availability = [];

    public ValueTask DeviceDiscoveredAsync(DeviceDescriptor descriptor) { lock (this) Discovered.Add(descriptor); return ValueTask.CompletedTask; }
    public ValueTask DeviceRemovedAsync(string deviceId) { lock (this) Removed.Add(deviceId); return ValueTask.CompletedTask; }
    public ValueTask StateChangedAsync(string deviceId, IReadOnlyDictionary<string, object?> changes) { lock (this) States.Add((deviceId, changes)); return ValueTask.CompletedTask; }
    public readonly List<(string DeviceId, bool Stale)> StaleChanges = [];
    public ValueTask AvailabilityChangedAsync(string deviceId, bool online) { lock (this) Availability.Add((deviceId, online)); return ValueTask.CompletedTask; }
    public ValueTask StaleChangedAsync(string deviceId, bool stale) { lock (this) StaleChanges.Add((deviceId, stale)); return ValueTask.CompletedTask; }
}

/// <summary>Manually advanced clock (timers only fire through explicit checks in these tests).</summary>
public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
