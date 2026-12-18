using System.Text.Json;
using HomeAutomation.Core.Adapters;
using HomeAutomation.Core.Automation;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;
using HomeAutomation.Core.Model;
using HomeAutomation.Tests.Infrastructure;

namespace HomeAutomation.Tests.Unit;

public class AutomationEngineTests
{
    /// <summary>In-memory adapter that records commands and reflects them as state.</summary>
    private sealed class FakeAdapter : IDeviceAdapter
    {
        public string Id => "fake";
        public IAdapterContext Ctx = null!;
        public readonly List<DeviceCommand> Commands = [];
        public Task StartAsync(IAdapterContext context, CancellationToken ct) { Ctx = context; return Task.CompletedTask; }
        public async Task<CommandResult> ExecuteAsync(DeviceCommand c, DeviceDescriptor d, CancellationToken ct)
        {
            lock (Commands) Commands.Add(c);
            await Ctx.StateChangedAsync(c.DeviceId, new Dictionary<string, object?> { [c.CapabilityId] = c.Value });
            return CommandResult.Ok;
        }
        public AdapterHealth GetHealth() => AdapterHealth.Healthy(2);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<(HomeEngine, AutomationEngine, FakeAdapter)> Setup()
    {
        var bus = new InMemoryEventBus();
        var engine = new HomeEngine(bus, new DeviceRegistry(bus));
        var fake = new FakeAdapter();
        await engine.AddAdapterAsync(fake);
        await fake.Ctx.DeviceDiscoveredAsync(new DeviceDescriptor
        {
            Id = "fake:sensor", Name = "Sensor", AdapterId = "fake",
            Capabilities = [Capability.Create("motion", CapabilityKinds.BinaryState, false), Capability.Create("temp", CapabilityKinds.Measurement, false, "°C"), Capability.Create("lux", CapabilityKinds.Measurement, false)],
        });
        await fake.Ctx.DeviceDiscoveredAsync(new DeviceDescriptor
        {
            Id = "fake:light", Name = "Light", AdapterId = "fake",
            Capabilities = [Capability.Create("light", CapabilityKinds.OnOff, true)],
        });
        return (engine, new AutomationEngine(engine), fake);
    }

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    private static AutomationRule MotionRule(int cooldown = 0, IReadOnlyList<StateMatch>? conditions = null) => new()
    {
        Id = "motion-light",
        Trigger = new StateMatch { DeviceId = "fake:sensor", CapabilityId = "motion:binary_state", EqualTo = J("true") },
        Conditions = conditions ?? [],
        Actions = [new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off", Value = J("true") }],
        CooldownMs = cooldown,
    };

    private static ValueTask Set(FakeAdapter f, string cap, object? v)
        => f.Ctx.StateChangedAsync("fake:sensor", new Dictionary<string, object?> { [cap] = v });

    [Fact]
    public async Task Fires_on_rising_edge_only()
    {
        var (engine, auto, fake) = await Setup();
        auto.Upsert(MotionRule());
        await Set(fake, "motion:binary_state", true);
        await Wait.UntilAsync(() => fake.Commands.Count == 1);
        await Set(fake, "temp:measurement", 20.0);        // unrelated change, motion still true
        await Task.Delay(50);
        Assert.Single(fake.Commands);
        await Set(fake, "motion:binary_state", false);
        await Set(fake, "motion:binary_state", true);
        await Wait.UntilAsync(() => fake.Commands.Count == 2);
        Assert.Equal(true, engine.Registry.Get("fake:light")!.State["light:on_off"]);
    }

    [Fact]
    public async Task Conditions_gate_the_actions()
    {
        var (_, auto, fake) = await Setup();
        auto.Upsert(MotionRule(conditions: [new StateMatch { DeviceId = "fake:sensor", CapabilityId = "lux:measurement", Below = 50 }]));
        await Set(fake, "lux:measurement", 300.0);
        await Set(fake, "motion:binary_state", true);
        await Task.Delay(80);
        Assert.Empty(fake.Commands);

        await Set(fake, "motion:binary_state", false);
        await Set(fake, "lux:measurement", 10.0);
        await Set(fake, "motion:binary_state", true);
        await Wait.UntilAsync(() => fake.Commands.Count == 1);
    }

    [Fact]
    public async Task Threshold_triggers_and_cooldown()
    {
        var (_, auto, fake) = await Setup();
        auto.Upsert(MotionRule(cooldown: 60_000) with
        {
            Trigger = new StateMatch { DeviceId = "fake:sensor", CapabilityId = "temp:measurement", Above = 28 },
        });
        await Set(fake, "temp:measurement", 25.0);
        await Set(fake, "temp:measurement", 29.0);
        await Wait.UntilAsync(() => fake.Commands.Count == 1);
        await Set(fake, "temp:measurement", 20.0);
        await Set(fake, "temp:measurement", 30.0);       // re-crosses, but inside cooldown
        await Task.Delay(80);
        Assert.Single(fake.Commands);
    }

    [Fact]
    public async Task Disabled_rule_does_nothing_and_triggered_event_is_published()
    {
        var (engine, auto, fake) = await Setup();
        var triggered = 0;
        using var _ = engine.Bus.Subscribe("t", e => { if (e is AutomationTriggeredEvent) Interlocked.Increment(ref triggered); return ValueTask.CompletedTask; });
        auto.Upsert(MotionRule() with { Enabled = false });
        await Set(fake, "motion:binary_state", true);
        await Task.Delay(50);
        Assert.Empty(fake.Commands);
        auto.Upsert(MotionRule());
        await Set(fake, "motion:binary_state", false);
        await Set(fake, "motion:binary_state", true);
        await Wait.UntilAsync(() => Volatile.Read(ref triggered) == 1);
    }

    [Theory]
    [InlineData("{\"deviceId\":\"d\",\"capabilityId\":\"c\",\"equalTo\":\"ON\"}", "on", true)]
    [InlineData("{\"deviceId\":\"d\",\"capabilityId\":\"c\",\"above\":5,\"below\":10}", 7.0, true)]
    [InlineData("{\"deviceId\":\"d\",\"capabilityId\":\"c\",\"above\":5,\"below\":10}", 12.0, false)]
    [InlineData("{\"deviceId\":\"d\",\"capabilityId\":\"c\",\"equalTo\":3}", 3.0, true)]
    [InlineData("{\"deviceId\":\"d\",\"capabilityId\":\"c\"}", 3.0, false)]
    public void Match_semantics(string json, object value, bool expected)
    {
        var m = JsonSerializer.Deserialize<StateMatch>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(expected, AutomationEngine.Matches(m, value));
    }

    [Fact]
    public async Task Store_round_trips_rules_atomically()
    {
        var dir = Directory.CreateTempSubdirectory();
        var store = new JsonAutomationStore(Path.Combine(dir.FullName, "a", "automations.json"));
        await store.SaveAsync([MotionRule(cooldown: 5)]);
        var loaded = await store.LoadAsync();
        Assert.Equal("motion-light", Assert.Single(loaded).Id);
        Assert.Equal(5, loaded[0].CooldownMs);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "a", "automations.json.tmp")));
        dir.Delete(true);
    }
}
