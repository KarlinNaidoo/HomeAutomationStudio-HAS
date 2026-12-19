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
        public TimeSpan SlowDeviceDelay = TimeSpan.FromSeconds(3);
        public Task StartAsync(IAdapterContext context, CancellationToken ct) { Ctx = context; return Task.CompletedTask; }
        public async Task<CommandResult> ExecuteAsync(DeviceCommand c, DeviceDescriptor d, CancellationToken ct)
        {
            if (c.DeviceId == "fake:slow") await Task.Delay(SlowDeviceDelay, CancellationToken.None);
            lock (Commands) Commands.Add(c);
            await Ctx.StateChangedAsync(c.DeviceId, new Dictionary<string, object?> { [c.CapabilityId] = c.Value });
            return CommandResult.Ok;
        }
        public AdapterHealth GetHealth() => AdapterHealth.Healthy(2);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<(HomeEngine, AutomationEngine, FakeAdapter)> Setup(int maxRunsPerMinute = AutomationEngine.DefaultMaxRunsPerMinute)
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
        await fake.Ctx.DeviceDiscoveredAsync(new DeviceDescriptor
        {
            Id = "fake:slow", Name = "Slow", AdapterId = "fake",
            Capabilities = [Capability.Create("relay", CapabilityKinds.OnOff, true)],
        });
        // Known starting state: the first value ever seen only establishes a rule's baseline.
        await fake.Ctx.StateChangedAsync("fake:sensor", new Dictionary<string, object?> { ["motion:binary_state"] = false });
        return (engine, new AutomationEngine(engine, maxRunsPerMinute: maxRunsPerMinute), fake);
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

    [Fact]
    public async Task First_value_after_restart_only_sets_the_baseline()
    {
        var bus = new InMemoryEventBus();
        var engine = new HomeEngine(bus, new DeviceRegistry(bus));
        var fake = new FakeAdapter();
        await engine.AddAdapterAsync(fake);
        using var auto = new AutomationEngine(engine);
        auto.Load([MotionRule()]);   // rules load before any device is known, like at boot
        await fake.Ctx.DeviceDiscoveredAsync(new DeviceDescriptor
        {
            Id = "fake:sensor", Name = "Sensor", AdapterId = "fake",
            Capabilities = [Capability.Create("motion", CapabilityKinds.BinaryState, false)],
        });
        await fake.Ctx.DeviceDiscoveredAsync(new DeviceDescriptor
        {
            Id = "fake:light", Name = "Light", AdapterId = "fake",
            Capabilities = [Capability.Create("light", CapabilityKinds.OnOff, true)],
        });
        await Set(fake, "motion:binary_state", true);   // retained state replayed by the broker
        await Task.Delay(80);
        Assert.Empty(fake.Commands);
        await Set(fake, "motion:binary_state", false);
        await Set(fake, "motion:binary_state", true);
        await Wait.UntilAsync(() => fake.Commands.Count == 1);
    }

    [Fact]
    public async Task Delayed_actions_are_cancelled_when_the_rule_is_removed_or_replaced()
    {
        var (_, auto, fake) = await Setup();
        var delayed = MotionRule() with
        {
            Actions = [new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off", Value = J("true"), DelayMs = 300 }],
        };
        auto.Upsert(delayed);
        await Set(fake, "motion:binary_state", true);
        await Task.Delay(50);
        Assert.True(auto.Remove(delayed.Id));
        await Task.Delay(500);
        Assert.Empty(fake.Commands);

        auto.Upsert(delayed);
        await Set(fake, "motion:binary_state", false);
        await Set(fake, "motion:binary_state", true);
        await Task.Delay(50);
        auto.Upsert(delayed with { Name = "edited" });
        await Task.Delay(500);
        Assert.Empty(fake.Commands);
    }

    [Fact]
    public async Task Fuse_stops_a_rule_that_runs_too_often()
    {
        var (_, auto, fake) = await Setup(maxRunsPerMinute: 3);
        auto.Upsert(MotionRule());
        for (var i = 0; i < 8; i++)
        {
            await Set(fake, "motion:binary_state", true);
            await Set(fake, "motion:binary_state", false);
        }
        await Wait.UntilAsync(() => fake.Commands.Count >= 3);
        await Task.Delay(150);
        Assert.Equal(3, fake.Commands.Count);
    }

    [Fact]
    public async Task Slow_device_does_not_stall_other_rules()
    {
        var (_, auto, fake) = await Setup();
        auto.Upsert(MotionRule() with
        {
            Id = "slow",
            Actions = [new AutomationAction { DeviceId = "fake:slow", CapabilityId = "relay:on_off", Value = J("true") }],
        });
        auto.Upsert(MotionRule() with
        {
            Id = "hot",
            Trigger = new StateMatch { DeviceId = "fake:sensor", CapabilityId = "temp:measurement", Above = 28 },
        });
        await Set(fake, "temp:measurement", 20.0);
        await Set(fake, "motion:binary_state", true);     // slow device takes 3 s
        await Set(fake, "temp:measurement", 30.0);
        await Wait.UntilAsync(() => { lock (fake.Commands) return fake.Commands.Any(c => c.DeviceId == "fake:light"); },
            TimeSpan.FromSeconds(1), "the light rule ran while the slow device was still busy");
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
    public async Task Corrupt_store_is_kept_aside_and_loads_empty()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "automations.json");
        await File.WriteAllTextAsync(path, "[{\"id\": \"broken\"");
        var store = new JsonAutomationStore(path);
        Assert.Empty(await store.LoadAsync());
        Assert.False(File.Exists(path));
        var aside = Assert.Single(Directory.GetFiles(dir.FullName, "automations.json.corrupt-*"));
        Assert.Equal("[{\"id\": \"broken\"", await File.ReadAllTextAsync(aside));
        dir.Delete(true);
    }

    [Fact]
    public async Task Concurrent_saves_end_with_the_newest_rules()
    {
        var dir = Directory.CreateTempSubdirectory();
        var (_, auto, _) = await Setup();
        var store = new JsonAutomationStore(Path.Combine(dir.FullName, "automations.json"));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            auto.Upsert(MotionRule() with { Id = $"r{i}" });
            await store.SaveAsync(() => auto.Rules);
        })));
        Assert.Equal(20, (await store.LoadAsync()).Count);
        dir.Delete(true);
    }

    [Fact]
    public async Task Validation_rejects_bad_rules()
    {
        var (engine, _, _) = await Setup();
        string? V(AutomationRule r) => AutomationValidation.Validate(r, engine.Registry);
        Assert.Null(V(MotionRule()));
        Assert.Contains("unknown device", V(MotionRule() with { Trigger = MotionRule().Trigger with { DeviceId = "fake:nope" } }));
        Assert.Contains("no capability", V(MotionRule() with { Trigger = MotionRule().Trigger with { CapabilityId = "x:y" } }));
        Assert.Contains("equalTo, above or below", V(MotionRule() with { Trigger = new StateMatch { DeviceId = "fake:sensor", CapabilityId = "temp:measurement" } }));
        Assert.Contains("condition 1", V(MotionRule(conditions: [new StateMatch { DeviceId = "", CapabilityId = "lux:measurement", Below = 5 }])));
        Assert.Contains("read-only", V(MotionRule() with { Actions = [new AutomationAction { DeviceId = "fake:sensor", CapabilityId = "temp:measurement", Value = J("1") }] }));
        Assert.Contains("delayMs", V(MotionRule() with { Actions = [MotionRule().Actions[0] with { DelayMs = -1 }] }));
        Assert.Contains("delayMs", V(MotionRule() with { Actions = [MotionRule().Actions[0] with { DelayMs = AutomationEngine.MaxDelayMs + 1 }] }));
        Assert.Contains("cooldownMs", V(MotionRule(cooldown: int.MaxValue)));
        Assert.Contains("at least one action", V(MotionRule() with { Actions = [] }));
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
