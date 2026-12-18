using System.Buffers;
using System.Text;
using MQTTnet;
using MQTTnet.Protocol;

namespace HomeAutomation.Simulator;

/// <summary>
/// Base class for a virtual device that speaks to a real MQTT broker exactly like the firmware it
/// imitates. Each device owns its own MQTT client (with a last-will), so killing it looks like a
/// real power cut to the hub.
/// </summary>
public abstract class SimulatedDevice : IAsyncDisposable
{
    private IMqttClient? _client;
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    public abstract string ClientId { get; }
    protected abstract (string Topic, string Payload) LastWill { get; }
    protected abstract IEnumerable<string> CommandSubscriptions { get; }

    /// <summary>Optional artificial firmware latency applied before reacting to a command.</summary>
    public TimeSpan ResponseDelay { get; set; } = TimeSpan.Zero;

    public bool IsConnected => _client?.IsConnected == true;

    /// <summary>When true the device reconnects and re-announces itself after losing the broker, like real firmware.</summary>
    public bool AutoReconnect { get; set; }
    private string? _host;
    private int _port;
    private bool _disposed;
    public int CommandsReceived => _commands;
    private int _commands;

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        _host = host;
        _port = port;
        _client?.Dispose();
        var client = new MqttClientFactory().CreateMqttClient();
        _client = client;
        client.ApplicationMessageReceivedAsync += async e =>
        {
            Interlocked.Increment(ref _commands);
            if (ResponseDelay > TimeSpan.Zero) await Task.Delay(ResponseDelay).ConfigureAwait(false);
            await OnCommandAsync(e.ApplicationMessage.Topic, Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray())).ConfigureAwait(false);
        };
        client.DisconnectedAsync += e =>
        {
            // Only a session that was up and then lost starts the reconnect loop (like ESPHome/Tasmota firmware).
            if (AutoReconnect && e.ClientWasConnected && !_disposed && ReferenceEquals(_client, client))
                _ = Task.Run(() => ReconnectLoopAsync(client));
            return Task.CompletedTask;
        };
        await SessionStartAsync(client, ct).ConfigureAwait(false);
    }

    private async Task SessionStartAsync(IMqttClient client, CancellationToken ct)
    {
        var (willTopic, willPayload) = LastWill;
        await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(_host, _port)
            .WithClientId(ClientId)
            .WithCleanSession()
            .WithWillTopic(willTopic)
            .WithWillPayload(willPayload)
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build(), ct).ConfigureAwait(false);
        foreach (var topic in CommandSubscriptions)
            await client.SubscribeAsync(topic, MqttQualityOfServiceLevel.AtLeastOnce, ct).ConfigureAwait(false);
        await AnnounceAsync().ConfigureAwait(false);
    }

    private async Task ReconnectLoopAsync(IMqttClient client)
    {
        var delay = TimeSpan.FromMilliseconds(500);
        while (!_disposed && ReferenceEquals(_client, client) && !client.IsConnected)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            try
            {
                await SessionStartAsync(client, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(10).Ticks));
            }
        }
    }

    /// <summary>Publishes discovery + online + initial state, as the firmware does on boot.</summary>
    protected abstract Task AnnounceAsync();

    protected abstract Task OnCommandAsync(string topic, string payload);

    protected async Task PublishAsync(string topic, string payload, bool retain = false)
    {
        if (_client is not { IsConnected: true }) return;
        await _publishLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(topic).WithPayload(payload).WithRetainFlag(retain)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build()).ConfigureAwait(false);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>Drops the TCP connection without a clean disconnect so the broker fires the last-will.</summary>
    public async Task PowerCutAsync()
    {
        if (_client is null) return;
        // Disposing without DISCONNECT makes the broker treat it as an unexpected drop.
        _client.Dispose();
        _client = null;
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_client is { IsConnected: true })
        {
            try { await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().WithReason(MqttClientDisconnectOptionsReason.DisconnectWithWillMessage).Build()).ConfigureAwait(false); }
            catch { /* best effort */ }
        }
        _client?.Dispose();
        GC.SuppressFinalize(this);
    }
}
