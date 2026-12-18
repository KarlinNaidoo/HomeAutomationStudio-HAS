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
}
