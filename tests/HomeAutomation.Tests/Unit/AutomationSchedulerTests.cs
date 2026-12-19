using System.Text.Json;
using HomeAutomation.Core.Automation;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;
using HomeAutomation.Gateway.Services;
using HomeAutomation.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeAutomation.Tests.Unit;

public class AutomationSchedulerTests
{
    /// <summary>Clock whose timers fire when it is advanced.</summary>
    private sealed class SteppingTime(DateTimeOffset start) : TimeProvider
    {
        private readonly List<StepTimer> _timers = [];
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() { lock (_timers) return _now; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new StepTimer(this, callback, state);
            t.Change(dueTime, period);
            return t;
        }

        public void Advance(TimeSpan by)
        {
            List<StepTimer> due;
            lock (_timers)
            {
                _now += by;
                due = _timers.Where(t => t.DueAt <= _now).ToList();
                foreach (var t in due) _timers.Remove(t);
            }
            foreach (var t in due) t.Fire();
        }

        private sealed class StepTimer(SteppingTime owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset DueAt;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._timers)
                {
                    owner._timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    DueAt = owner._now + dueTime;
                    owner._timers.Add(this);
                }
                return true;
            }
            public void Fire() => callback(state);
            public void Dispose() { lock (owner._timers) owner._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Fact]
    public async Task Scheduler_skips_the_start_minute_and_fires_each_due_minute_once()
    {
        var bus = new InMemoryEventBus();
        var engine = new HomeEngine(bus, new DeviceRegistry(bus));
        using var auto = new AutomationEngine(engine);
        var triggered = 0;
        using var sub = bus.Subscribe("t", e => { if (e is AutomationTriggeredEvent) Interlocked.Increment(ref triggered); return ValueTask.CompletedTask; });
        auto.Upsert(new AutomationRule
        {
            Id = "s",
            Trigger = new StateMatch { Time = "04:00" },
            // The device doesn't exist: the action fails, but the rule still fires (and is counted).
            Actions = [new AutomationAction { DeviceId = "x:light", CapabilityId = "light:on_off", Value = JsonDocument.Parse("true").RootElement }],
        });
        var data = Directory.CreateTempSubdirectory();
        var home = new HomeConfigStore(Path.Combine(data.FullName, "home.json"), bus);   // Africa/Johannesburg by default
        var time = new SteppingTime(DateTimeOffset.Parse("2026-12-21T02:00:20Z"));          // hub starts at 04:00:20 SAST
        var scheduler = new AutomationScheduler(auto, home, time, NullLogger<AutomationScheduler>.Instance);
        await scheduler.StartAsync(CancellationToken.None);
        for (var i = 0; i < 30; i++) { time.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(5); }   // 04:00:20 -> 04:02:50
        Assert.Equal(0, Volatile.Read(ref triggered));   // started inside 04:00: a restart never fires that minute again

        time.Advance(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(3));   // the next day, 04:00 minus a few seconds
        for (var i = 0; i < 30; i++) { time.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(5); }
        await Wait.UntilAsync(() => Volatile.Read(ref triggered) == 1);
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref triggered));
        await scheduler.StopAsync(CancellationToken.None);
        data.Delete(true);
    }
}
