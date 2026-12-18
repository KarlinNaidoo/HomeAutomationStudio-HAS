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
    /// <summary>Lines the firmware would print on its serial console.</summary>
    public event Action<string>? Serial;

    /// <summary>Every MQTT message the device sends or receives (for packet sniffing in the sandbox).</summary>
    public event Action<MqttTraffic>? Traffic;

    /// <summary>Raised when an established broker session drops unexpectedly (not on <see cref="PowerCutAsync"/>).</summary>
    public event Action? ConnectionLost;

    /// <summary>IP address the device reports about itself (assigned by DHCP in the sandbox).</summary>
    public string Ip { get; set; } = "192.168.1.50";

    /// <summary>Retained discovery topics this firmware publishes; cleared on factory reset.</summary>
    public virtual IEnumerable<string> DiscoveryTopics => [];

    protected void Print(string line) => Serial?.Invoke(line);

    private IMqttClient? _client;
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    public abstract string ClientId { get; }
    protected abstract (string Topic, string Payload) LastWill { get; }
    protected abstract IEnumerable<string> CommandSubscriptions { get; }

    /// <summary>Optional artificial firmware latency applied before reacting to a command.</summary>
    public TimeSpan ResponseDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Connected, subscribed to its command topics and announced: commands sent now will be heard.</summary>
    public bool IsConnected => _client?.IsConnected == true && _session == _client;
    private IMqttClient? _session;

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
            var payloadText = Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray());
            Traffic?.Invoke(new MqttTraffic(false, e.ApplicationMessage.Topic, payloadText, e.ApplicationMessage.Retain));
            if (ResponseDelay > TimeSpan.Zero) await Task.Delay(ResponseDelay).ConfigureAwait(false);
            await OnCommandAsync(e.ApplicationMessage.Topic, payloadText).ConfigureAwait(false);
        };
        client.DisconnectedAsync += e =>
        {
            if (e.ClientWasConnected && !_disposed && ReferenceEquals(_client, client))
                ConnectionLost?.Invoke();
            // Only a session that was up and then lost starts the reconnect loop (like ESPHome/Tasmota firmware).
            if (AutoReconnect && e.ClientWasConnected && !_disposed && ReferenceEquals(_client, client))
                _ = Task.Run(() => ReconnectLoopAsync(client));
            return Task.CompletedTask;
        };
        await SessionStartAsync(client, ct).ConfigureAwait(false);
    }

    private async Task SessionStartAsync(IMqttClient client, CancellationToken ct)
    {
        _session = null;
        var (willTopic, willPayload) = LastWill;
        await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(_host, _port)
            .WithClientId(ClientId)
            .WithCleanSession()
            .WithTimeout(TimeSpan.FromSeconds(5))
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithWillTopic(willTopic)
            .WithWillPayload(willPayload)
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build(), ct).ConfigureAwait(false);
        foreach (var topic in CommandSubscriptions)
            await client.SubscribeAsync(topic, MqttQualityOfServiceLevel.AtLeastOnce, ct).ConfigureAwait(false);
        await AnnounceAsync().ConfigureAwait(false);
        _session = client;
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
            Traffic?.Invoke(new MqttTraffic(true, topic, payload, retain));
            await _client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(topic).WithPayload(payload).WithRetainFlag(retain)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build()).ConfigureAwait(false);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>Factory reset: removes the device's retained discovery so the hub forgets it.</summary>
    public async Task ClearDiscoveryAsync()
    {
        foreach (var t in DiscoveryTopics) await PublishAsync(t, "", retain: true).ConfigureAwait(false);
    }

    /// <summary>Drops the TCP connection without a clean disconnect so the broker fires the last-will.</summary>
    public async Task PowerCutAsync()
    {
        if (_client is null) return;
        // Disposing without DISCONNECT makes the broker treat it as an unexpected drop.
        var client = _client;
        _client = null;
        client.Dispose();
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

/// <summary>One MQTT message seen at the device.</summary>
public sealed record MqttTraffic(bool Outbound, string Topic, string Payload, bool Retain)
{
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
}
