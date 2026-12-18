using System.Text.Json;
using HomeAutomation.Core.Events;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace HomeAutomation.Gateway.Services;

/// <summary>
/// Mirrors every engine event onto NATS (subject <c>has.events.&lt;type&gt;.&lt;device&gt;</c>) so other
/// services (analytics, AI, media) can follow the home without touching the core process.
/// </summary>
public sealed class NatsBridge(IEventBus bus, IOptions<GatewayOptions> options, ILogger<NatsBridge> logger) : IHostedService, IAsyncDisposable
{
    private NatsConnection? _nats;
    private IDisposable? _sub;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var o = options.Value.Nats;
        if (string.IsNullOrWhiteSpace(o.Url))
        {
            logger.LogInformation("NATS bridge disabled (no Nats:Url configured)");
            return;
        }
        _nats = new NatsConnection(new NatsOpts { Url = o.Url, Name = "has-core", MaxReconnectRetry = -1 });
        _ = ConnectInBackground(_nats);
        _sub = bus.Subscribe("nats-bridge", async evt =>
        {
            if (_nats.ConnectionState != NatsConnectionState.Open) return;
            var (kind, device) = evt switch
            {
                StateChangedEvent e => ("state", e.DeviceId),
                AvailabilityChangedEvent e => ("availability", e.DeviceId),
                DeviceAddedEvent e => ("device_added", e.Device.Id),
                DeviceRemovedEvent e => ("device_removed", e.DeviceId),
                CommandIssuedEvent e => ("command", e.Command.DeviceId),
                AutomationTriggeredEvent e => ("automation", e.TriggerDeviceId),
                HomeConfigChangedEvent => ("home_config", "all"),
                _ => ("other", "none"),
            };
            var subject = $"{o.SubjectPrefix}.events.{kind}.{SubjectToken(device)}";
            var bytes = JsonSerializer.SerializeToUtf8Bytes<HomeEvent>(evt, Json.Options);
            await _nats.PublishAsync(subject, bytes);
        }, capacity: 16384);
    }

    private async Task ConnectInBackground(NatsConnection nats)
    {
        try
        {
            await nats.ConnectAsync();
            logger.LogInformation("Connected to NATS");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "NATS not reachable yet; the client keeps retrying");
        }
    }

    /// <summary>NATS subject tokens may not contain '.', '*', '>' or whitespace.</summary>
    public static string SubjectToken(string s)
        => string.Create(s.Length, s, (span, src) =>
        {
            for (var i = 0; i < src.Length; i++)
                span[i] = src[i] is '.' or '*' or '>' or ' ' ? '_' : src[i];
        });

    public async Task StopAsync(CancellationToken cancellationToken) => await DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        _sub?.Dispose();
        _sub = null;
        if (_nats is not null) await _nats.DisposeAsync();
        _nats = null;
    }
}
