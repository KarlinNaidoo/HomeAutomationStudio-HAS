using HomeAutomation.Core.Events;
using HomeAutomation.Tests.Infrastructure;

namespace HomeAutomation.Tests.Unit;

public class EventBusTests
{
    private static HomeEvent Evt(int i) => new DeviceRemovedEvent($"d{i}");

    [Fact]
    public async Task Fans_out_to_every_subscriber_in_order()
    {
        using var bus = new InMemoryEventBus();
        var a = new List<string>();
        var b = new List<string>();
        using var s1 = bus.Subscribe("a", e => { lock (a) a.Add(((DeviceRemovedEvent)e).DeviceId); return ValueTask.CompletedTask; });
        using var s2 = bus.Subscribe("b", e => { lock (b) b.Add(((DeviceRemovedEvent)e).DeviceId); return ValueTask.CompletedTask; });
        for (var i = 0; i < 1000; i++) bus.Publish(Evt(i));
        await Wait.UntilAsync(() => a.Count == 1000 && b.Count == 1000);
        Assert.Equal(Enumerable.Range(0, 1000).Select(i => $"d{i}"), a);
        Assert.Equal(a, b);
    }

    [Fact]
    public async Task Slow_subscriber_does_not_block_publisher_or_others()
    {
        using var bus = new InMemoryEventBus();
        var gate = new TaskCompletionSource();
        var fast = 0;
        using var slow = bus.Subscribe("slow", async _ => await gate.Task, capacity: 10);
        using var quick = bus.Subscribe("fast", _ => { Interlocked.Increment(ref fast); return ValueTask.CompletedTask; }, capacity: 20_000);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10_000; i++) bus.Publish(Evt(i));
        sw.Stop();

        await Wait.UntilAsync(() => Volatile.Read(ref fast) == 10_000);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"publishing took {sw.ElapsedMilliseconds} ms");
        Assert.True(bus.DroppedPerSubscriber()["slow"] > 0);
        gate.SetResult();
    }

    [Fact]
    public async Task Full_queue_keeps_the_newest_events()
    {
        using var bus = new InMemoryEventBus();
        var gate = new TaskCompletionSource();
        var seen = new List<string>();
        using var sub = bus.Subscribe("s", async e => { await gate.Task; lock (seen) seen.Add(((DeviceRemovedEvent)e).DeviceId); }, capacity: 5);
        for (var i = 0; i < 100; i++) bus.Publish(Evt(i));
        gate.SetResult();
        await Wait.UntilAsync(() => seen.Contains("d99"));
    }

    [Fact]
    public async Task Throwing_subscriber_does_not_break_the_bus()
    {
        using var bus = new InMemoryEventBus();
        var count = 0;
        using var bad = bus.Subscribe("bad", _ => throw new InvalidOperationException("boom"));
        using var good = bus.Subscribe("good", _ => { Interlocked.Increment(ref count); return ValueTask.CompletedTask; });
        for (var i = 0; i < 50; i++) bus.Publish(Evt(i));
        await Wait.UntilAsync(() => Volatile.Read(ref count) == 50);
    }

    [Fact]
    public async Task Unsubscribe_stops_delivery()
    {
        using var bus = new InMemoryEventBus();
        var count = 0;
        var sub = bus.Subscribe("s", _ => { Interlocked.Increment(ref count); return ValueTask.CompletedTask; });
        bus.Publish(Evt(1));
        await Wait.UntilAsync(() => Volatile.Read(ref count) == 1);
        sub.Dispose();
        bus.Publish(Evt(2));
        await Task.Delay(50);
        Assert.Equal(1, count);
    }
}
