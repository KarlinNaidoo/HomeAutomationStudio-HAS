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
    public int CommandsReceived => _commands;
    private int _commands;

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        _client?.Dispose();
        _client = new MqttClientFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += async e =>
        {
            Interlocked.Increment(ref _commands);
            if (ResponseDelay > TimeSpan.Zero) await Task.Delay(ResponseDelay, ct).ConfigureAwait(false);
            await OnCommandAsync(e.ApplicationMessage.Topic, Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray())).ConfigureAwait(false);
        };
        var (willTopic, willPayload) = LastWill;
        await _client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId(ClientId)
            .WithCleanSession()
            .WithWillTopic(willTopic)
            .WithWillPayload(willPayload)
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build(), ct).ConfigureAwait(false);
        foreach (var topic in CommandSubscriptions)
            await _client.SubscribeAsync(topic, MqttQualityOfServiceLevel.AtLeastOnce, ct).ConfigureAwait(false);
        await AnnounceAsync().ConfigureAwait(false);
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
        if (_client is { IsConnected: true })
        {
            try { await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().WithReason(MqttClientDisconnectOptionsReason.DisconnectWithWillMessage).Build()).ConfigureAwait(false); }
            catch { /* best effort */ }
        }
        _client?.Dispose();
        GC.SuppressFinalize(this);
    }
}
