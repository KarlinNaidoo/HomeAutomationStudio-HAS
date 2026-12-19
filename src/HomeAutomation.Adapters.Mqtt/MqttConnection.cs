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
    /// <summary>
    /// Registers a handler. Subscriptions survive reconnects. Dispose the result to remove the handler; the broker
    /// subscription is dropped when its last handler goes.
    /// </summary>
    Task<IDisposable> SubscribeAsync(string topicFilter, Func<MqttMessage, Task> handler, CancellationToken ct = default);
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
    /// <summary>How long to wait before retrying a subscription the broker refused or that failed.</summary>
    public TimeSpan SubscribeRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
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
    private ImmutableList<Registration> _handlers = [];
    /// <summary>Filters the broker has confirmed for the current session; reconciled against the handlers.</summary>
    private ImmutableHashSet<string> _brokerFilters = ImmutableHashSet.Create<string>(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _brokerGate = new(1, 1); // keeps subscribe/unsubscribe packets for a filter in order
    private DateTimeOffset _reconcileAfter;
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
                    // Clean session: the broker remembers nothing, so every filter has to be subscribed again.
                    lock (_gate) _brokerFilters = _brokerFilters.Clear();
                    await ReconcileAsync(_cts.Token).ConfigureAwait(false);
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
            else if (DateTimeOffset.UtcNow >= _reconcileAfter)
            {
                // Retries subscriptions that failed after the connection itself succeeded.
                try { await ReconcileAsync(_cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
            }
            try { await Task.Delay(_client.IsConnected ? TimeSpan.FromMilliseconds(500) : delay, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task<IDisposable> SubscribeAsync(string topicFilter, Func<MqttMessage, Task> handler, CancellationToken ct = default)
    {
        var reg = new Registration(this, topicFilter, handler);
        lock (_gate) _handlers = _handlers.Add(reg);
        if (_client.IsConnected)
        {
            // A failure here is not fatal: the supervisor keeps retrying missing subscriptions.
            try { await EnsureSubscribedAsync(topicFilter, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return reg;
    }

    /// <summary>Number of handlers registered (for tests and diagnostics).</summary>
    public int HandlerCount => _handlers.Count;

    private void Unregister(Registration reg)
    {
        bool lastForFilter;
        lock (_gate)
        {
            if (!_handlers.Contains(reg)) return;
            _handlers = _handlers.Remove(reg);
            lastForFilter = _handlers.All(h => h.Filter != reg.Filter);
            if (lastForFilter) _brokerFilters = _brokerFilters.Remove(reg.Filter);
        }
        if (lastForFilter && _client.IsConnected)
            _ = UnsubscribeOnBrokerAsync(reg.Filter);
    }

    private async Task UnsubscribeOnBrokerAsync(string filter)
    {
        try
        {
            await _brokerGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                lock (_gate)
                    if (_handlers.Any(h => h.Filter == filter)) return; // re-registered meanwhile: keep it
                await _client.UnsubscribeAsync(filter, _cts.Token).ConfigureAwait(false);
            }
            finally { _brokerGate.Release(); }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "MQTT unsubscribe from {Filter} failed", filter); }
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        string[] missing;
        lock (_gate) missing = _handlers.Select(h => h.Filter).Distinct().Where(f => !_brokerFilters.Contains(f)).ToArray();
        foreach (var filter in missing)
        {
            if (!_client.IsConnected) return;
            try { await EnsureSubscribedAsync(filter, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // Logged in EnsureSubscribedAsync; retried a little later rather than every supervisor tick.
                _reconcileAfter = DateTimeOffset.UtcNow + _options.SubscribeRetryDelay;
            }
        }
    }

    private async Task EnsureSubscribedAsync(string filter, CancellationToken ct)
    {
        await _brokerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
                if (_brokerFilters.Contains(filter)) return;
            var result = await _client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(f => f.WithTopic(filter).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
                .Build(), ct).ConfigureAwait(false);
            var code = result.Items.FirstOrDefault()?.ResultCode;
            if (code is not (MqttClientSubscribeResultCode.GrantedQoS0 or MqttClientSubscribeResultCode.GrantedQoS1 or MqttClientSubscribeResultCode.GrantedQoS2))
                throw new InvalidOperationException($"broker refused the subscription ({code})");
            lock (_gate)
                if (_handlers.Any(h => h.Filter == filter)) _brokerFilters = _brokerFilters.Add(filter);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "MQTT subscribe to {Filter} failed; will retry", filter);
            throw;
        }
        finally
        {
            _brokerGate.Release();
        }
    }

    private sealed class Registration(MqttConnection owner, string filter, Func<MqttMessage, Task> handler) : IDisposable
    {
        public string Filter { get; } = filter;
        public Func<MqttMessage, Task> Handler { get; } = handler;
        public void Dispose() => owner.Unregister(this);
    }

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
        foreach (var reg in _handlers)
        {
            if (!MqttTopic.Matches(reg.Filter, app.Topic)) continue;
            try { await reg.Handler(message).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogError(ex, "MQTT handler for {Filter} failed on {Topic}", reg.Filter, app.Topic); }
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
    /// <summary>
    /// True for a concrete topic we may subscribe to or publish on: no wildcards (+, #), no empty levels and no NUL.
    /// Topics from discovery payloads are untrusted; a "#" there would subscribe to all traffic on the broker.
    /// </summary>
    public static bool IsValidTopic(string? topic)
    {
        if (string.IsNullOrEmpty(topic) || topic.Length > 65535) return false;
        if (topic.AsSpan().IndexOfAny('+', '#', '\0') >= 0) return false;
        foreach (var level in topic.Split('/'))
            if (level.Length == 0) return false;
        return true;
    }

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
