using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Protocol;

namespace HomeAutomation.Adapters.Mqtt;

public sealed record MqttMessage(string Topic, ReadOnlyMemory<byte> Payload, bool Retained)
{
    public string PayloadText => Encoding.UTF8.GetString(Payload.Span);
}

public interface IMqttConnection
{
    bool IsConnected { get; }
    /// <summary>Registers a handler. Subscriptions survive reconnects.</summary>
    Task SubscribeAsync(string topicFilter, Func<MqttMessage, Task> handler, CancellationToken ct = default);
    Task PublishAsync(string topic, string payload, bool retain = false, CancellationToken ct = default);
}

public sealed record MqttConnectionOptions
{
    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 1883;
    public string ClientId { get; init; } = "homeautomation-" + Environment.MachineName.ToLowerInvariant();
    public string? Username { get; init; }
    public string? Password { get; init; }
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Self-healing MQTT connection: reconnects with exponential back-off and re-subscribes every
/// filter after a reconnect, so adapters never have to care about broker restarts.
/// </summary>
public sealed class MqttConnection : IMqttConnection, IAsyncDisposable
{
    private readonly MqttConnectionOptions _options;
    private readonly ILogger _logger;
    private readonly IMqttClient _client;
    private readonly CancellationTokenSource _cts = new();
    private ImmutableList<(string Filter, Func<MqttMessage, Task> Handler)> _handlers = [];
    private readonly Lock _gate = new();
    private Task? _supervisor;
    private readonly TaskCompletionSource _firstConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MqttConnection(MqttConnectionOptions options, ILogger<MqttConnection>? logger = null)
    {
        _options = options;
        _logger = logger ?? NullLogger<MqttConnection>.Instance;
        _client = new MqttClientFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += OnMessage;
    }

    public bool IsConnected => _client.IsConnected;
    public long ReconnectCount { get; private set; }

    /// <summary>Recent messages received and sent, for the UI's traffic view.</summary>
    public MqttTraffic Traffic { get; } = new();

    /// <summary>Starts the connection supervisor and waits (up to <paramref name="waitFor"/>) for the first connection.</summary>
    public async Task StartAsync(TimeSpan? waitFor = null, CancellationToken ct = default)
    {
        _supervisor ??= Task.Run(SuperviseAsync);
        if (waitFor is { } w)
        {
            try { await _firstConnect.Task.WaitAsync(w, ct).ConfigureAwait(false); }
            catch (TimeoutException) { _logger.LogWarning("MQTT broker {Host}:{Port} not reachable yet; will keep retrying", _options.Host, _options.Port); }
        }
    }

    private async Task SuperviseAsync()
    {
        var delay = TimeSpan.FromMilliseconds(250);
        while (!_cts.IsCancellationRequested)
        {
            if (!_client.IsConnected)
            {
                try
                {
                    var builder = new MqttClientOptionsBuilder()
                        .WithTcpServer(_options.Host, _options.Port)
                        .WithClientId(_options.ClientId)
                        .WithCleanSession()
                        .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
                        .WithTimeout(TimeSpan.FromSeconds(5));
                    if (_options.Username is not null) builder = builder.WithCredentials(_options.Username, _options.Password);
                    await _client.ConnectAsync(builder.Build(), _cts.Token).ConfigureAwait(false);
                    foreach (var filter in _handlers.Select(h => h.Filter).Distinct())
                        await SubscribeOnBrokerAsync(filter, _cts.Token).ConfigureAwait(false);
                    if (_firstConnect.Task.IsCompleted) ReconnectCount++;
                    _firstConnect.TrySetResult();
                    _logger.LogInformation("Connected to MQTT broker {Host}:{Port}", _options.Host, _options.Port);
                    delay = TimeSpan.FromMilliseconds(250);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "MQTT connect failed, retrying in {Delay}", delay);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxReconnectDelay.Ticks));
                }
            }
            try { await Task.Delay(_client.IsConnected ? TimeSpan.FromMilliseconds(500) : delay, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task SubscribeAsync(string topicFilter, Func<MqttMessage, Task> handler, CancellationToken ct = default)
    {
        bool isNewFilter;
        lock (_gate)
        {
            isNewFilter = !_handlers.Any(h => h.Filter == topicFilter);
            _handlers = _handlers.Add((topicFilter, handler));
        }
        if (isNewFilter && _client.IsConnected)
            await SubscribeOnBrokerAsync(topicFilter, ct).ConfigureAwait(false);
    }

    private Task SubscribeOnBrokerAsync(string filter, CancellationToken ct)
        => _client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(f => f.WithTopic(filter).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .Build(), ct);

    public async Task PublishAsync(string topic, string payload, bool retain = false, CancellationToken ct = default)
    {
        if (!_client.IsConnected) throw new InvalidOperationException("MQTT broker not connected");
        var msg = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        await _client.PublishAsync(msg, ct).ConfigureAwait(false);
        Traffic.Record("out", topic, payload, retain);
    }

    private async Task OnMessage(MqttApplicationMessageReceivedEventArgs e)
    {
        var app = e.ApplicationMessage;
        var message = new MqttMessage(app.Topic, app.Payload.ToArray(), app.Retain);
        Traffic.Record("in", app.Topic, message.PayloadText, app.Retain);
        foreach (var (filter, handler) in _handlers)
        {
            if (!MqttTopic.Matches(filter, app.Topic)) continue;
            try { await handler(message).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogError(ex, "MQTT handler for {Filter} failed on {Topic}", filter, app.Topic); }
        }
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_supervisor is not null) await _supervisor.ConfigureAwait(false);
        try
        {
            if (_client.IsConnected) await _client.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MQTT disconnect failed");
        }
        _client.Dispose();
        _cts.Dispose();
    }
}

public static class MqttTopic
{
    /// <summary>MQTT topic filter matching with + and # wildcards.</summary>
    public static bool Matches(string filter, string topic)
    {
        var f = filter.AsSpan();
        var t = topic.AsSpan();
        while (true)
        {
            var fi = f.IndexOf('/');
            var ti = t.IndexOf('/');
            var fSeg = fi < 0 ? f : f[..fi];
            var tSeg = ti < 0 ? t : t[..ti];
            if (fSeg is "#") return true;
            if (fSeg is not "+" && !fSeg.SequenceEqual(tSeg)) return false;
            if (fi < 0 || ti < 0)
            {
                if (fi < 0 && ti < 0) return true;
                // "a/#" also matches "a"
                return ti < 0 && f[(fi + 1)..] is "#";
            }
            f = f[(fi + 1)..];
            t = t[(ti + 1)..];
        }
    }
}
