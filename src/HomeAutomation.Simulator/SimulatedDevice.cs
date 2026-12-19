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

    // Replaced from several threads (connect, power cut, dispose, publishing): always read it once into a local.
    private IMqttClient? _client;
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private Func<MqttApplicationMessageReceivedEventArgs, Task>? _onMessage;
    private Func<MqttClientDisconnectedEventArgs, Task>? _onDisconnected;

    public abstract string ClientId { get; }
    protected abstract (string Topic, string Payload) LastWill { get; }
    protected abstract IEnumerable<string> CommandSubscriptions { get; }

    /// <summary>Optional artificial firmware latency applied before reacting to a command.</summary>
    public TimeSpan ResponseDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Connected, subscribed to its command topics and announced: commands sent now will be heard.</summary>
    public bool IsConnected { get { var c = _client; return c?.IsConnected == true && ReferenceEquals(_session, c); } }
    private volatile IMqttClient? _session;

    /// <summary>When true the device reconnects and re-announces itself after losing the broker, like real firmware.</summary>
    public bool AutoReconnect { get; set; }
    private string? _host;
    private int _port;
    private volatile bool _disposed;
    public int CommandsReceived => _commands;
    private int _commands;

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        _host = host;
        _port = port;
        var client = new MqttClientFactory().CreateMqttClient();
        Retire(Interlocked.Exchange(ref _client, client));
        _onMessage = async e =>
        {
            Interlocked.Increment(ref _commands);
            var payloadText = Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray());
            Traffic?.Invoke(new MqttTraffic(false, e.ApplicationMessage.Topic, payloadText, e.ApplicationMessage.Retain));
            if (ResponseDelay > TimeSpan.Zero) await Task.Delay(ResponseDelay).ConfigureAwait(false);
            await OnCommandAsync(e.ApplicationMessage.Topic, payloadText).ConfigureAwait(false);
        };
        _onDisconnected = e =>
        {
            if (e.ClientWasConnected && !_disposed && ReferenceEquals(_client, client))
                ConnectionLost?.Invoke();
            // Only a session that was up and then lost starts the reconnect loop (like ESPHome/Tasmota firmware).
            if (AutoReconnect && e.ClientWasConnected && !_disposed && ReferenceEquals(_client, client))
                _ = Task.Run(() => ReconnectLoopAsync(client));
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += _onMessage;
        client.DisconnectedAsync += _onDisconnected;
        await SessionStartAsync(client, ct).ConfigureAwait(false);
    }

    /// <summary>Unhooks and disposes a client that is no longer the device's session (no DISCONNECT: looks like a drop).</summary>
    private void Retire(IMqttClient? old)
    {
        if (old is null) return;
        if (_onMessage is not null) old.ApplicationMessageReceivedAsync -= _onMessage;
        if (_onDisconnected is not null) old.DisconnectedAsync -= _onDisconnected;
        if (ReferenceEquals(_session, old)) _session = null;
        try { old.Dispose(); } catch { /* already gone */ }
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
            var client = _client;
            if (client is not { IsConnected: true }) return;
            Traffic?.Invoke(new MqttTraffic(true, topic, payload, retain));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(topic).WithPayload(payload).WithRetainFlag(retain)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build(), timeout.Token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { /* power cut while publishing */ }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>Publishes empty retained payloads to remove stale retained topics (e.g. discovery from an older naming scheme).</summary>
    public async Task ClearRetainedAsync(IEnumerable<string> topics)
    {
        foreach (var t in topics) await PublishAsync(t, "", retain: true).ConfigureAwait(false);
    }

    /// <summary>Factory reset: removes the device's retained discovery so the hub forgets it.</summary>
    public async Task ClearDiscoveryAsync()
    {
        foreach (var t in DiscoveryTopics) await PublishAsync(t, "", retain: true).ConfigureAwait(false);
    }

    /// <summary>Drops the TCP connection without a clean disconnect so the broker fires the last-will.</summary>
    public async Task PowerCutAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is null) return;
        // Let an in-flight publish finish (bounded) so we don't dispose under it.
        var locked = await _publishLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        try
        {
            // Disposing without DISCONNECT makes the broker treat it as an unexpected drop.
            Retire(client);
        }
        finally
        {
            if (locked) _publishLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        var client = Interlocked.Exchange(ref _client, null);
        if (client is not null)
        {
            var locked = await _publishLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            try
            {
                if (client.IsConnected)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().WithReason(MqttClientDisconnectOptionsReason.DisconnectWithWillMessage).Build(), timeout.Token).ConfigureAwait(false); }
                    catch { /* best effort */ }
                }
                Retire(client);
            }
            finally
            {
                if (locked) _publishLock.Release();
            }
        }
        // The owner is done with this firmware: drop its subscribers so nothing leaks into the next instance.
        Serial = null;
        Traffic = null;
        ConnectionLost = null;
        GC.SuppressFinalize(this);
    }
}

/// <summary>One MQTT message seen at the device.</summary>
public sealed record MqttTraffic(bool Outbound, string Topic, string Payload, bool Retain)
{
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
}
