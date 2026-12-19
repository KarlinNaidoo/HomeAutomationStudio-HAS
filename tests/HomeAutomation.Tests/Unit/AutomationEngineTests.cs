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
        auto.Upsert(delayed with { Actions = [delayed.Actions[0] with { DelayMs = 301 }] });   // a real change
        await Task.Delay(500);
        Assert.Empty(fake.Commands);
    }

    [Fact]
    public async Task Renaming_or_pausing_keeps_pending_delayed_actions()
    {
        var (_, auto, fake) = await Setup();
        var delayed = MotionRule() with
        {
            Actions = [new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off", Value = J("true"), DelayMs = 200 }],
        };
        auto.Upsert(delayed);
        await Set(fake, "motion:binary_state", true);
        await Task.Delay(30);
        auto.Upsert(delayed with { Name = "renamed", Enabled = false });
        await Wait.UntilAsync(() => fake.Commands.Count == 1, because: "the pending action survived a rename/pause");
        Assert.NotNull(auto.LastRunAt(delayed.Id));
    }

    private static AutomationRule DelayedOff(int delayMs) => MotionRule() with
    {
        Actions =
        [
            new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off", Value = J("true") },
            new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off", Value = J("false"), DelayMs = delayMs },
        ],
    };

    [Fact]
    public async Task Pending_off_actions_run_now_when_the_rule_is_edited_or_deleted()
    {
        var (_, auto, fake) = await Setup();
        auto.Upsert(DelayedOff(60_000));
        await Set(fake, "motion:binary_state", true);
        await Wait.UntilAsync(() => fake.Commands.Count == 1);
        Assert.Single(auto.PendingActions());
        Assert.True(auto.Remove("motion-light"));
        await Wait.UntilAsync(() => fake.Commands.Count == 2, because: "the pending off ran when the rule was deleted");
        Assert.Equal(false, fake.Commands[1].Value);
        Assert.Empty(auto.PendingActions());

        auto.Upsert(DelayedOff(60_000));
        await Set(fake, "motion:binary_state", false);
        await Set(fake, "motion:binary_state", true);
        await Wait.UntilAsync(() => fake.Commands.Count == 3);
        auto.Upsert(DelayedOff(30_000)); // a real change
        await Wait.UntilAsync(() => fake.Commands.Count == 4, because: "the pending off ran when the rule was edited");
        Assert.Equal(false, fake.Commands[3].Value);
    }

    [Fact]
    public async Task Pending_actions_survive_a_restart()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("has-pending").FullName, "pending.json");
        var (engine, _, fake) = await Setup();
        var store = new PendingActionStore(path);
        var auto = new AutomationEngine(engine, pendingStore: store);
        auto.Load([DelayedOff(60_000)]);
        await Set(fake, "motion:binary_state", true);
        await Wait.UntilAsync(() => fake.Commands.Count == 1);
        Assert.Single(store.Load());
        auto.Dispose(); // shutdown keeps the file
        Assert.Single(store.Load());

        // Next start: an overdue off runs at once; a future one waits; an overdue "on" from long ago is dropped.
        var saved = store.Load()[0];
        store.Save(
        [
            saved with { DueAt = DateTimeOffset.UtcNow.AddMinutes(-5) },
            saved with { Id = "later", DueAt = DateTimeOffset.UtcNow.AddHours(1) },
            saved with { Id = "stale-on", Action = saved.Action with { Value = J("true") }, DueAt = DateTimeOffset.UtcNow.AddHours(-3) },
        ]);
        var restarted = new AutomationEngine(engine, pendingStore: store);
        restarted.Load([DelayedOff(60_000)]);
        await Wait.UntilAsync(() => fake.Commands.Count == 2, because: "the overdue off was replayed");
        Assert.Equal(false, fake.Commands[1].Value);
        Assert.Equal("later", Assert.Single(restarted.PendingActions()).Id);
        Assert.Equal("later", Assert.Single(store.Load()).Id);
        await Task.Delay(100);
        Assert.Equal(2, fake.Commands.Count);
        restarted.Dispose();
    }

    [Fact]
    public async Task Re_enabling_a_rule_does_not_fire_on_a_change_seen_while_paused()
    {
        var (_, auto, fake) = await Setup();
        var hot = MotionRule() with { Trigger = new StateMatch { DeviceId = "fake:sensor", CapabilityId = "temp:measurement", Above = 28 } };
        await Set(fake, "temp:measurement", 25.0);
        await Task.Delay(50);
        auto.Upsert(hot);
        auto.Upsert(hot with { Enabled = false });
        await Set(fake, "temp:measurement", 30.0);   // crossed while paused
        await Task.Delay(80);                        // let the engine see it while paused
        auto.Upsert(hot);                            // re-enabled while already hot
        await Set(fake, "temp:measurement", 31.0);   // still hot: no new edge
        await Task.Delay(80);
        Assert.Empty(fake.Commands);
        await Set(fake, "temp:measurement", 20.0);
        await Set(fake, "temp:measurement", 29.0);
        await Wait.UntilAsync(() => fake.Commands.Count == 1);
    }

    [Fact]
    public async Task Validation_with_a_previous_version_handles_missing_values_and_cleared_location()
    {
        var (engine, _, _) = await Setup();
        var stored = MotionRule();
        var noValue = stored with { Actions = [new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off" }] };
        Assert.Contains("needs a value", AutomationValidation.Validate(noValue, engine.Registry, previous: stored));
        Assert.False(AutomationEngine.SameBehaviour(stored, noValue));

        var sun = ScheduleRule(new StateMatch { Sun = "sunset" });
        Assert.Null(AutomationValidation.Validate(sun with { Enabled = false, Name = "x" }, engine.Registry, previous: sun, hasLocation: false));
        Assert.Contains("latitude", AutomationValidation.Validate(sun with { CooldownMs = 1 }, engine.Registry, previous: sun, hasLocation: false));
    }

    [Fact]
    public async Task Time_in_the_spring_forward_gap_fires_right_after_it()
    {
        var (_, auto, _) = await Setup();
        auto.Upsert(ScheduleRule(new StateMatch { Time = "01:30" }));
        var ctx = new ScheduleContext(TimeZoneInfo.FindSystemTimeZoneById("Europe/London"));
        // 29 Mar 2026: 01:00 GMT jumps to 02:00 BST, so 01:30 never happens.
        var start = DateTimeOffset.Parse("2026-03-29T00:00:00Z");
        var firedAt = Enumerable.Range(0, 180).Select(m => start.AddMinutes(m)).Where(t => auto.RunSchedule(t, ctx) == 1).ToList();
        Assert.Equal([DateTimeOffset.Parse("2026-03-29T01:00:00Z")], firedAt);
    }

    [Fact]
    public async Task Actions_on_one_device_keep_their_order()
    {
        var (engine, auto, fake) = await Setup();
        auto.Upsert(MotionRule() with { Id = "on" });
        auto.Upsert(MotionRule() with
        {
            Id = "off",
            Trigger = new StateMatch { DeviceId = "fake:sensor", CapabilityId = "motion:binary_state", EqualTo = J("false") },
            Actions = [new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off", Value = J("false") }],
        });
        for (var i = 0; i < 10; i++)
        {
            await Set(fake, "motion:binary_state", true);
            await Set(fake, "motion:binary_state", false);
        }
        await Wait.UntilAsync(() => { lock (fake.Commands) return fake.Commands.Count == 20; });
        lock (fake.Commands)
            Assert.Equal(Enumerable.Range(0, 20).Select(i => (object)(i % 2 == 0)), fake.Commands.Select(c => c.Value));
        Assert.Equal(false, engine.Registry.Get("fake:light")!.State["light:on_off"]);
    }

    private static readonly TimeZoneInfo Joburg = TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg");

    private static AutomationRule ScheduleRule(StateMatch trigger, IReadOnlyList<StateMatch>? conditions = null) => new()
    {
        Id = "sched",
        Trigger = trigger,
        Conditions = conditions ?? [],
        Actions = [new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off", Value = J("true") }],
    };

    [Fact]
    public async Task Time_trigger_fires_once_in_its_minute_on_its_days_in_the_home_zone()
    {
        var (_, auto, fake) = await Setup();
        auto.Upsert(ScheduleRule(new StateMatch { Time = "04:00", Days = [1, 2, 3, 4, 5] }));
        var ctx = new ScheduleContext(Joburg);
        var monday0400 = DateTimeOffset.Parse("2026-12-21T02:00:00Z");   // 04:00 SAST, a Monday
        Assert.Equal(0, auto.RunSchedule(monday0400.AddMinutes(-1), ctx));
        Assert.Equal(1, auto.RunSchedule(monday0400.AddSeconds(5), ctx));
        Assert.Equal(0, auto.RunSchedule(monday0400.AddSeconds(40), ctx));   // same minute: no double fire
        Assert.Equal(0, auto.RunSchedule(monday0400.AddMinutes(1), ctx));
        Assert.Equal(0, auto.RunSchedule(monday0400.AddDays(5), ctx));       // Saturday
        Assert.Equal(0, auto.RunSchedule(monday0400, ScheduleContext.Utc));  // 02:00 in UTC
        await Wait.UntilAsync(() => fake.Commands.Count == 1);

        auto.Upsert(ScheduleRule(new StateMatch { Time = "04:00" }) with { Enabled = false });
        Assert.Equal(0, auto.RunSchedule(monday0400.AddDays(1), ctx));
    }

    [Fact]
    public async Task Schedule_respects_conditions()
    {
        var (_, auto, fake) = await Setup();
        auto.Upsert(ScheduleRule(new StateMatch { Time = "18:30" },
            [new StateMatch { DeviceId = "fake:sensor", CapabilityId = "lux:measurement", Below = 50 }]));
        await Set(fake, "lux:measurement", 300.0);
        var t = DateTimeOffset.Parse("2026-12-21T16:30:00Z");
        Assert.Equal(0, auto.RunSchedule(t, new ScheduleContext(Joburg)));
        await Set(fake, "lux:measurement", 10.0);
        Assert.Equal(1, auto.RunSchedule(t.AddDays(1), new ScheduleContext(Joburg)));
    }

    [Fact]
    public void Sunrise_and_sunset_are_close_to_almanac_times()
    {
        // Johannesburg, 21 Dec 2026: sunrise about 05:13 SAST (03:13 UTC), sunset about 19:01 SAST (17:01 UTC).
        var rise = SunTimes.Compute(new DateOnly(2026, 12, 21), -26.2, 28.05, sunrise: true)!.Value;
        var set = SunTimes.Compute(new DateOnly(2026, 12, 21), -26.2, 28.05, sunrise: false)!.Value;
        Assert.InRange(rise, DateTimeOffset.Parse("2026-12-21T03:08:00Z"), DateTimeOffset.Parse("2026-12-21T03:18:00Z"));
        Assert.InRange(set, DateTimeOffset.Parse("2026-12-21T16:56:00Z"), DateTimeOffset.Parse("2026-12-21T17:06:00Z"));
        Assert.Null(SunTimes.Compute(new DateOnly(2026, 12, 21), 80, 0, sunrise: true));   // polar night
    }

    [Fact]
    public async Task Sun_trigger_fires_at_offset_from_sunset()
    {
        var (_, auto, _) = await Setup();
        auto.Upsert(ScheduleRule(new StateMatch { Sun = "sunset", OffsetMinutes = -30 }));
        var ctx = new ScheduleContext(Joburg, -26.2, 28.05);
        var set = SunTimes.Compute(new DateOnly(2026, 12, 21), -26.2, 28.05, sunrise: false)!.Value.AddMinutes(-30);
        var fired = Enumerable.Range(-90, 120).Count(m => auto.RunSchedule(set.AddMinutes(m), ctx) == 1);
        Assert.Equal(1, fired);
        Assert.Equal(0, auto.RunSchedule(set, ScheduleContext.Utc with { Zone = Joburg }));   // no location: never
    }

    [Fact]
    public async Task Schedule_and_value_validation()
    {
        var (engine, _, _) = await Setup();
        string? V(AutomationRule r, bool location = true) => AutomationValidation.Validate(r, engine.Registry, hasLocation: location);
        Assert.Null(V(ScheduleRule(new StateMatch { Time = "04:00", Days = [1, 5] })));
        Assert.Null(V(ScheduleRule(new StateMatch { Time = "4:05" })));
        Assert.Contains("HH:mm", V(ScheduleRule(new StateMatch { Time = "24:00" })));
        Assert.Contains("HH:mm", V(ScheduleRule(new StateMatch { Time = "noon" })));
        Assert.Contains("days", V(ScheduleRule(new StateMatch { Time = "04:00", Days = [7] })));
        Assert.Contains("device", V(ScheduleRule(new StateMatch { Time = "04:00", DeviceId = "fake:sensor" })));
        Assert.Contains("not both", V(ScheduleRule(new StateMatch { Time = "04:00", Sun = "sunset" })));
        Assert.Contains("latitude", V(ScheduleRule(new StateMatch { Sun = "sunrise" }), location: false));
        Assert.Contains("offsetMinutes", V(ScheduleRule(new StateMatch { Sun = "sunrise", OffsetMinutes = 721 })));
        Assert.Contains("sunrise", V(ScheduleRule(new StateMatch { Sun = "noon" })));
        Assert.Contains("trigger", V(MotionRule(conditions: [new StateMatch { Time = "04:00" }])));
        Assert.Contains("true/false", V(MotionRule() with { Actions = [MotionRule().Actions[0] with { Value = J("\"banana\"") }] }));
        Assert.Null(V(MotionRule() with { Actions = [MotionRule().Actions[0] with { Value = J("\"toggle\"") }] }));
    }

    [Fact]
    public async Task Pausing_a_rule_that_refers_to_a_forgotten_device_is_allowed()
    {
        var (engine, _, _) = await Setup();
        var stored = MotionRule() with { Actions = [new AutomationAction { DeviceId = "fake:gone", CapabilityId = "x:on_off", Value = J("true") }] };
        Assert.Contains("unknown device", AutomationValidation.Validate(stored, engine.Registry));
        Assert.Null(AutomationValidation.Validate(stored with { Enabled = false, Name = "paused" }, engine.Registry, previous: stored));
        Assert.Contains("unknown device", AutomationValidation.Validate(stored with { CooldownMs = 5 }, engine.Registry, previous: stored));
        Assert.Equal(["fake:sensor", "fake:gone"], stored.ReferencedDevices());
    }

    [Fact]
    public async Task Dispose_stops_workers_and_pending_actions()
    {
        var (_, auto, fake) = await Setup();
        auto.Upsert(MotionRule() with
        {
            Actions = [new AutomationAction { DeviceId = "fake:light", CapabilityId = "light:on_off", Value = J("true"), DelayMs = 150 }],
        });
        await Set(fake, "motion:binary_state", true);
        auto.Dispose();
        await Task.Delay(300);
        Assert.Empty(fake.Commands);
        Assert.Equal(0, auto.RunSchedule(DateTimeOffset.UtcNow, ScheduleContext.Utc));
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
