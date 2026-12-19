using System.Net;
using System.Net.Sockets;
using MQTTnet.Server;

namespace HomeAutomation.Tests.Infrastructure;

/// <summary>Real MQTT broker running in-process on a free port, so integration tests need no Docker.</summary>
public sealed class TestBroker : IAsyncDisposable
{
    private MqttServer? _server;
    public int Port { get; }
    /// <summary>When set and it returns true for a filter, the broker refuses that subscription.</summary>
    public Func<string, bool>? RejectSubscription { get; set; }

    private TestBroker(int port) => Port = port;

    public static async Task<TestBroker> StartAsync(int? port = null)
    {
        var broker = new TestBroker(port ?? FreePort());
        await broker.StartServerAsync();
        return broker;
    }

    private async Task StartServerAsync()
    {
        var factory = new MqttServerFactory();
        var options = factory.CreateServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointPort(Port)
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointBoundIPV6Address(IPAddress.None) // CI containers often have no IPv6
            .Build();
        _server = factory.CreateMqttServer(options);
        _server.InterceptingSubscriptionAsync += e =>
        {
            if (RejectSubscription?.Invoke(e.TopicFilter.Topic) == true)
            {
                e.ProcessSubscription = false;
                e.Response.ReasonCode = MQTTnet.Protocol.MqttSubscribeReasonCode.UnspecifiedError;
            }
            return Task.CompletedTask;
        };
        await _server.StartAsync();
    }

    /// <summary>Simulates a broker crash/restart. Retained messages are lost like a broker without persistence.</summary>
    public async Task RestartAsync(TimeSpan downtime)
    {
        await StopAsync();
        await Task.Delay(downtime);
        await StartServerAsync();
    }

    public async Task StopAsync()
    {
        if (_server is null) return;
        await _server.StopAsync();
        _server.Dispose();
        _server = null;
    }

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
