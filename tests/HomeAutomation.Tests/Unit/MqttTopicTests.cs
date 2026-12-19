using HomeAutomation.Adapters.Mqtt;

namespace HomeAutomation.Tests.Unit;

public class MqttTopicTests
{
    [Theory]
    [InlineData("a/b/c", "a/b/c", true)]
    [InlineData("a/+/c", "a/b/c", true)]
    [InlineData("a/+/c", "a/b/d", false)]
    [InlineData("a/#", "a/b/c", true)]
    [InlineData("a/#", "a", true)]
    [InlineData("#", "x/y", true)]
    [InlineData("a/+", "a/b/c", false)]
    [InlineData("a/b", "a/b/c", false)]
    [InlineData("a/b/c", "a/b", false)]
    [InlineData("tasmota/discovery/+/config", "tasmota/discovery/DC4F22A1B2C3/config", true)]
    [InlineData("stat/sonoff/+", "stat/sonoff/POWER1", true)]
    public void Matches_follows_mqtt_wildcard_rules(string filter, string topic, bool expected)
        => Assert.Equal(expected, MqttTopic.Matches(filter, topic));

    [Fact]
    public void Traffic_ring_keeps_the_latest_messages_in_order()
    {
        var t = new MqttTraffic(capacity: 3);
        for (var n = 1; n <= 5; n++) t.Record("in", $"t/{n}", $"p{n}", false);
        Assert.Equal(["t/3", "t/4", "t/5"], t.Since().Select(e => e.Topic));
        Assert.Equal(["t/5"], t.Since(4).Select(e => e.Topic));
        Assert.Empty(t.Since(5));
    }

    [Theory]
    [InlineData("a/b/c", true)]
    [InlineData("zigbee2mqtt/plug/set", true)]
    [InlineData("#", false)]
    [InlineData("a/+/c", false)]
    [InlineData("a/b#", false)]
    [InlineData("a//c", true)]
    [InlineData("/a", true)]
    [InlineData("a/", true)]
    [InlineData("a/\0", false)]
    [InlineData("", false)]
    public void Concrete_topics_are_validated(string topic, bool valid) => Assert.Equal(valid, MqttTopic.IsValidTopic(topic));

    [Fact]
    public async Task Refused_subscription_is_retried_after_connect()
    {
        await using var broker = await Infrastructure.TestBroker.StartAsync();
        var refuse = true;
        broker.RejectSubscription = f => refuse && f == "test/flaky";
        await using var mqtt = new MqttConnection(new MqttConnectionOptions
        {
            Host = "127.0.0.1", Port = broker.Port, ClientId = "t-" + Guid.NewGuid().ToString("N")[..6],
            SubscribeRetryDelay = TimeSpan.FromMilliseconds(100),
        });
        var received = 0;
        await mqtt.SubscribeAsync("test/flaky", _ => { Interlocked.Increment(ref received); return Task.CompletedTask; });
        await mqtt.StartAsync(TimeSpan.FromSeconds(5));
        await mqtt.PublishAsync("test/flaky", "1");
        await Task.Delay(200);
        Assert.Equal(0, Volatile.Read(ref received));   // broker refused it

        refuse = false;
        await Infrastructure.Wait.UntilAsync(async () =>
        {
            await mqtt.PublishAsync("test/flaky", "2");
            return Volatile.Read(ref received) > 0;
        }, TimeSpan.FromSeconds(5), "subscription retried");
    }

    [Fact]
    public async Task Disposing_the_last_handler_drops_the_subscription()
    {
        await using var broker = await Infrastructure.TestBroker.StartAsync();
        await using var mqtt = new MqttConnection(new MqttConnectionOptions { Host = "127.0.0.1", Port = broker.Port, ClientId = "t-" + Guid.NewGuid().ToString("N")[..6] });
        await mqtt.StartAsync(TimeSpan.FromSeconds(5));
        var a = await mqtt.SubscribeAsync("x/y", _ => Task.CompletedTask);
        var b = await mqtt.SubscribeAsync("x/y", _ => Task.CompletedTask);
        Assert.Equal(2, mqtt.HandlerCount);
        a.Dispose();
        a.Dispose();
        Assert.Equal(1, mqtt.HandlerCount);
        b.Dispose();
        Assert.Equal(0, mqtt.HandlerCount);
    }
}
