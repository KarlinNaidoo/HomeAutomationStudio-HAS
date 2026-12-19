using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeAutomation.Core.Adapters;
using HomeAutomation.Core.Model;
using Microsoft.Extensions.Logging;

namespace HomeAutomation.Adapters.Mqtt;

/// <summary>
/// Adapter for devices that announce themselves with MQTT discovery messages: ESPHome first,
/// and anything else speaking the same format (Tasmota with SetOption19, Zigbee2MQTT, OpenMQTTGateway...).
/// Entities that share a device identifier are merged into one device.
/// Devices without an availability topic are marked offline after <c>staleAfter</c> without any message
/// (default 10 minutes; zero or negative disables it) and come back online with their next message.
/// </summary>
public sealed class MqttDiscoveryAdapter(IMqttConnection mqtt, string discoveryPrefix = "homeassistant", TimeSpan? staleAfter = null, TimeProvider? time = null)
    : IDeviceAdapter
{
    public const string AdapterId = "mqtt";
    public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromMinutes(10);
    public string Id => AdapterId;

    private readonly TimeSpan _staleAfter = staleAfter ?? DefaultStaleAfter;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private ITimer? _staleTimer;

    private readonly ConcurrentDictionary<string, DeviceEntry> _devices = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Func<string, Task>>> _topicHandlers = new(StringComparer.Ordinal);
    private IAdapterContext? _ctx;
    private long _messages;

    public async Task StartAsync(IAdapterContext context, CancellationToken cancellationToken)
    {
        _ctx = context;
        await mqtt.SubscribeAsync($"{discoveryPrefix}/#", OnDiscoveryAsync, cancellationToken).ConfigureAwait(false);
        if (_staleAfter > TimeSpan.Zero)
        {
            var period = TimeSpan.FromTicks(Math.Clamp(_staleAfter.Ticks / 4, TimeSpan.FromMilliseconds(50).Ticks, TimeSpan.FromSeconds(30).Ticks));
            _staleTimer = _time.CreateTimer(_ => _ = CheckStaleAsync(), null, period, period);
        }
    }

    /// <summary>Marks devices without an availability topic offline when they have been silent for too long.</summary>
    public async Task CheckStaleAsync()
    {
        if (_ctx is null || _staleAfter <= TimeSpan.Zero) return;
        var now = _time.GetUtcNow();
        foreach (var device in _devices.Values)
        {
            bool goOffline;
            lock (device)
            {
                goOffline = !device.Stale && !device.Entities.Values.Any(e => e.Availability.Count > 0)
                            && now - device.LastMessage >= _staleAfter;
                if (goOffline) device.Stale = true;
            }
            if (!goOffline) continue;
            try
            {
                _ctx.Logger.LogInformation("No message from {Device} for {Minutes:F0} min; marking it offline", device.Id, _staleAfter.TotalMinutes);
                await _ctx.AvailabilityChangedAsync(device.Id, false).ConfigureAwait(false);
            }
            catch (Exception ex) { _ctx.Logger.LogWarning(ex, "Marking {Device} offline failed", device.Id); }
        }
    }

    public static string DeviceIdFor(string deviceKey) => $"{AdapterId}:{deviceKey}";

    private async Task OnDiscoveryAsync(MqttMessage msg)
    {
        if (!msg.Topic.EndsWith("/config", StringComparison.Ordinal)) return;
        Interlocked.Increment(ref _messages);
        var ctx = _ctx!;

        if (msg.Payload.Length == 0)
        {
            await RemoveEntityByTopicAsync(msg.Topic).ConfigureAwait(false);
            return;
        }

        var entity = HaDiscovery.Parse(discoveryPrefix, msg.Topic, msg.PayloadText);
        if (entity is null)
        {
            ctx.Logger.LogDebug("Ignoring unsupported discovery message on {Topic}", msg.Topic);
            return;
        }

        var deviceId = DeviceIdFor(entity.DeviceKey);
        var device = _devices.GetOrAdd(deviceId, id => new DeviceEntry(id) { LastMessage = _time.GetUtcNow() });
        lock (device)
        {
            device.Entities[entity.ObjectId] = entity;
            device.ConfigTopics[msg.Topic] = entity.ObjectId;
        }

        foreach (var (topic, online, offline) in entity.Availability)
            await RouteAsync(topic, $"{deviceId}|avail", payload =>
            {
                if (payload == online) return ctx.AvailabilityChangedAsync(deviceId, true).AsTask();
                if (payload == offline) return ctx.AvailabilityChangedAsync(deviceId, false).AsTask();
                return Task.CompletedTask;
            }).ConfigureAwait(false);

        await ctx.DeviceDiscoveredAsync(BuildDescriptor(device)).ConfigureAwait(false);

        if (entity.StateTopic is { } st)
            await RouteAsync(st, $"{deviceId}|{entity.ObjectId}", payload => OnStateAsync(deviceId, entity, payload)).ConfigureAwait(false);
    }

    private async Task RemoveEntityByTopicAsync(string configTopic)
    {
        foreach (var device in _devices.Values)
        {
            bool empty;
            lock (device)
            {
                if (!device.ConfigTopics.Remove(configTopic, out var objectId)) continue;
                device.Entities.Remove(objectId);
                empty = device.Entities.Count == 0;
            }
            if (empty)
            {
                _devices.TryRemove(device.Id, out _);
                await _ctx!.DeviceRemovedAsync(device.Id).ConfigureAwait(false);
            }
            else
            {
                await _ctx!.DeviceDiscoveredAsync(BuildDescriptor(device)).ConfigureAwait(false);
            }
            return;
        }
    }

    /// <summary>Routes a topic to a keyed handler; one broker subscription per topic.</summary>
    private async Task RouteAsync(string topic, string key, Func<string, Task> handler)
    {
        var isNew = false;
        var handlers = _topicHandlers.GetOrAdd(topic, _ => { isNew = true; return new(StringComparer.Ordinal); });
        handlers[key] = handler;
        if (isNew)
        {
            await mqtt.SubscribeAsync(topic, async m =>
            {
                Interlocked.Increment(ref _messages);
                if (!_topicHandlers.TryGetValue(m.Topic, out var hs)) return;
                var text = m.PayloadText;
                foreach (var h in hs.Values) await h(text).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }

    private async Task OnStateAsync(string deviceId, DiscoveredEntity e, string payload)
    {
        if (!_devices.TryGetValue(deviceId, out var dev)) return;
        bool wasStale;
        lock (dev)
        {
            if (!dev.Entities.TryGetValue(e.ObjectId, out var current) || current != e) return;
            dev.LastMessage = _time.GetUtcNow();
            wasStale = dev.Stale;
            dev.Stale = false;
        }
        if (wasStale) await _ctx!.AvailabilityChangedAsync(deviceId, true).ConfigureAwait(false);
        var changes = ParseState(e, payload);
        if (changes.Count > 0) await _ctx!.StateChangedAsync(deviceId, changes).ConfigureAwait(false);
    }

    public static Dictionary<string, object?> ParseState(DiscoveredEntity e, string payload)
    {
        var changes = new Dictionary<string, object?>();
        var c = e.ObjectId;
        switch (e.Component)
        {
            case "light" when e.JsonSchema:
                JsonObject? json;
                try { json = JsonNode.Parse(payload) as JsonObject; }
                catch (JsonException) { return changes; }
                if (json is null) return changes;
                if (json["state"]?.ToString() is { } s) changes[Capability.MakeId(c, CapabilityKinds.OnOff)] = s == "ON";
                if (e.Brightness && json["brightness"] is JsonValue b && b.TryGetValue<double>(out var bri))
                    changes[Capability.MakeId(c, CapabilityKinds.Brightness)] = Math.Round(bri / e.BrightnessScale * 100, 1);
                if (e.Rgb && json["color"] is JsonObject col
                    && col["r"] is JsonValue r && col["g"] is JsonValue g && col["b"] is JsonValue bl)
                    changes[Capability.MakeId(c, CapabilityKinds.ColorRgb)] = new RgbColor(
                        (byte)r.GetValue<double>(), (byte)g.GetValue<double>(), (byte)bl.GetValue<double>());
                if (e.ColorTemp && json["color_temp"] is JsonValue ct && ct.TryGetValue<double>(out var mireds))
                    changes[Capability.MakeId(c, CapabilityKinds.ColorTemperature)] = mireds;
                if (e.Effects is not null && json["effect"]?.ToString() is { } fx)
                    changes[Capability.MakeId(c, CapabilityKinds.Effect)] = fx;
                break;

            case "light":
            case "switch":
            {
                var v = HaDiscovery.ExtractValue(payload, e.ValueJsonPath);
                if (v == (e.StateOn ?? e.PayloadOn)) changes[Capability.MakeId(c, CapabilityKinds.OnOff)] = true;
                else if (v == (e.StateOff ?? e.PayloadOff)) changes[Capability.MakeId(c, CapabilityKinds.OnOff)] = false;
                break;
            }

            case "binary_sensor":
            {
                var v = HaDiscovery.ExtractValue(payload, e.ValueJsonPath);
                if (v == e.PayloadOn) changes[Capability.MakeId(c, CapabilityKinds.BinaryState)] = true;
                else if (v == e.PayloadOff) changes[Capability.MakeId(c, CapabilityKinds.BinaryState)] = false;
                break;
            }

            case "sensor":
            {
                var v = HaDiscovery.ExtractValue(payload, e.ValueJsonPath);
                if (HaDiscovery.TryParseNumber(v, out var d)) changes[Capability.MakeId(c, CapabilityKinds.Measurement)] = d;
                break;
            }
        }
        return changes;
    }

    public async Task<CommandResult> ExecuteAsync(DeviceCommand command, DeviceDescriptor device, CancellationToken cancellationToken)
    {
        if (!_devices.TryGetValue(command.DeviceId, out var dev)) return CommandResult.Fail("unknown device");
        var cap = device.FindCapability(command.CapabilityId)!;
        DiscoveredEntity? e;
        lock (dev) dev.Entities.TryGetValue(cap.Component, out e);
        if (e?.CommandTopic is null)
            return CommandResult.Fail("entity has no command topic");

        string payload;
        if (e.Component == "light" && e.JsonSchema)
        {
            var json = new JsonObject { ["state"] = "ON" };
            switch (cap.Kind)
            {
                case CapabilityKinds.OnOff:
                    json["state"] = command.Value is true ? "ON" : "OFF";
                    break;
                case CapabilityKinds.Brightness:
                    var pct = (double)command.Value!;
                    if (pct <= 0) json["state"] = "OFF";
                    else json["brightness"] = (int)Math.Round(pct / 100 * e.BrightnessScale);
                    break;
                case CapabilityKinds.ColorRgb:
                    var rgb = (RgbColor)command.Value!;
                    json["color"] = new JsonObject { ["r"] = rgb.R, ["g"] = rgb.G, ["b"] = rgb.B };
                    break;
                case CapabilityKinds.ColorTemperature:
                    json["color_temp"] = (int)Math.Round((double)command.Value!);
                    break;
                case CapabilityKinds.Effect:
                    json["effect"] = (string)command.Value!;
                    break;
                default:
                    return CommandResult.Fail("unsupported capability");
            }
            payload = json.ToJsonString();
        }
        else if (cap.Kind == CapabilityKinds.OnOff)
        {
            payload = command.Value is true ? e.PayloadOn : e.PayloadOff;
        }
        else
        {
            return CommandResult.Fail("unsupported capability");
        }

        await mqtt.PublishAsync(e.CommandTopic, payload, retain: false, cancellationToken).ConfigureAwait(false);
        return CommandResult.Ok;
    }

    public AdapterHealth GetHealth()
        => mqtt.IsConnected
            ? AdapterHealth.Healthy(_devices.Count, $"{Interlocked.Read(ref _messages)} messages")
            : new AdapterHealth(HealthStatus.Unhealthy, "MQTT broker disconnected", _devices.Count);

    private static DeviceDescriptor BuildDescriptor(DeviceEntry device)
    {
        lock (device)
        {
            var entities = device.Entities.Values.OrderBy(e => e.ObjectId, StringComparer.Ordinal).ToList();
            var first = entities.FirstOrDefault(e => e.DeviceName is not null) ?? entities[0];
            var caps = new List<Capability>();
            foreach (var e in entities)
            {
                var c = e.ObjectId;
                var writable = e.CommandTopic is not null;
                switch (e.Component)
                {
                    case "light":
                        caps.Add(Capability.Create(c, CapabilityKinds.OnOff, writable));
                        if (e.Brightness) caps.Add(Capability.Create(c, CapabilityKinds.Brightness, writable, "%", 0, 100));
                        if (e.Rgb) caps.Add(Capability.Create(c, CapabilityKinds.ColorRgb, writable));
                        if (e.ColorTemp) caps.Add(Capability.Create(c, CapabilityKinds.ColorTemperature, writable, "mired", e.MinMireds, e.MaxMireds));
                        if (e.Effects is { Count: > 0 }) caps.Add(Capability.Create(c, CapabilityKinds.Effect, writable, options: e.Effects));
                        break;
                    case "switch":
                        caps.Add(Capability.Create(c, CapabilityKinds.OnOff, writable, deviceClass: e.DeviceClass));
                        break;
                    case "binary_sensor":
                        caps.Add(Capability.Create(c, CapabilityKinds.BinaryState, false, deviceClass: e.DeviceClass));
                        break;
                    case "sensor":
                        caps.Add(Capability.Create(c, CapabilityKinds.Measurement, false, e.Unit, deviceClass: e.DeviceClass));
                        break;
                }
            }
            var meta = entities.ToDictionary(e => "name." + e.ObjectId, e => e.Name ?? e.ObjectId);
            meta["protocol"] = "mqtt-discovery";
            // Base topic ("lounge-climate") lets the UI attribute raw MQTT traffic to this device.
            if (entities.Select(e => e.StateTopic ?? e.CommandTopic).FirstOrDefault(t => t is not null) is { } topic) meta["topic"] = topic.Split('/')[0];
            if (entities.Select(e => e.SuggestedArea).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) is { } area) meta["area"] = area;
            return new DeviceDescriptor
            {
                Id = device.Id,
                Name = first.DeviceName ?? first.Name ?? first.DeviceKey,
                AdapterId = AdapterId,
                Manufacturer = first.Manufacturer,
                Model = first.Model,
                Firmware = first.Firmware,
                Capabilities = caps,
                Metadata = meta,
            };
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_staleTimer is not null) await _staleTimer.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class DeviceEntry(string id)
    {
        public string Id { get; } = id;
        public DateTimeOffset LastMessage { get; set; }
        public bool Stale { get; set; }
        public Dictionary<string, DiscoveredEntity> Entities { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ConfigTopics { get; } = new(StringComparer.Ordinal);
    }
}
