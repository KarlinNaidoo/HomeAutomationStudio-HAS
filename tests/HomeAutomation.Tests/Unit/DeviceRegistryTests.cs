using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;
using HomeAutomation.Core.Model;
using HomeAutomation.Tests.Infrastructure;

namespace HomeAutomation.Tests.Unit;

public class DeviceRegistryTests
{
    private static DeviceDescriptor Lamp(string id = "x:lamp", params Capability[] extra) => new()
    {
        Id = id,
        Name = "Lamp",
        AdapterId = "x",
        Capabilities = [Capability.Create("light", CapabilityKinds.OnOff, true), .. extra],
    };

    private static async Task<List<HomeEvent>> Collect(InMemoryEventBus bus, Action act, int expected)
    {
        var events = new List<HomeEvent>();
        using var _ = bus.Subscribe("t", e => { lock (events) events.Add(e); return ValueTask.CompletedTask; });
        act();
        await Wait.UntilAsync(() => events.Count >= expected);
        await Task.Delay(30);
        return events;
    }

    [Fact]
    public async Task Only_real_changes_are_published()
    {
        using var bus = new InMemoryEventBus();
        var reg = new DeviceRegistry(bus);
        reg.Upsert(Lamp());
        var events = await Collect(bus, () =>
        {
            reg.ApplyState("x:lamp", new Dictionary<string, object?> { ["light:on_off"] = true });
            reg.ApplyState("x:lamp", new Dictionary<string, object?> { ["light:on_off"] = true });   // duplicate
            reg.ApplyState("x:lamp", new Dictionary<string, object?> { ["light:on_off"] = false });
        }, 2);
        Assert.Equal(2, events.OfType<StateChangedEvent>().Count());
        Assert.Equal(false, reg.Get("x:lamp")!.State["light:on_off"]);
    }

    [Fact]
    public void Unknown_capabilities_and_devices_are_ignored()
    {
        using var bus = new InMemoryEventBus();
        var reg = new DeviceRegistry(bus);
        reg.Upsert(Lamp());
        Assert.Empty(reg.ApplyState("x:lamp", new Dictionary<string, object?> { ["bogus"] = 1.0 }));
        Assert.Empty(reg.ApplyState("x:nope", new Dictionary<string, object?> { ["light:on_off"] = true }));
    }

    [Fact]
    public async Task Rediscovery_with_identical_descriptor_is_silent()
    {
        using var bus = new InMemoryEventBus();
        var reg = new DeviceRegistry(bus);
        var events = await Collect(bus, () => { reg.Upsert(Lamp()); reg.Upsert(Lamp()); }, 1);
        Assert.Single(events.OfType<DeviceAddedEvent>());
    }

    [Fact]
    public void Descriptor_update_keeps_state_of_surviving_capabilities()
    {
        using var bus = new InMemoryEventBus();
        var reg = new DeviceRegistry(bus);
        reg.Upsert(Lamp(extra: Capability.Create("light", CapabilityKinds.Brightness, true)));
        reg.ApplyState("x:lamp", new Dictionary<string, object?> { ["light:on_off"] = true, ["light:brightness"] = 50.0 });
        reg.Upsert(Lamp());
        var s = reg.Get("x:lamp")!.State;
        Assert.Equal(true, s["light:on_off"]);
        Assert.False(s.ContainsKey("light:brightness"));
    }

    [Fact]
    public async Task Availability_changes_publish_once()
    {
        using var bus = new InMemoryEventBus();
        var reg = new DeviceRegistry(bus);
        reg.Upsert(Lamp());
        var events = await Collect(bus, () =>
        {
            reg.SetAvailability("x:lamp", false);
            reg.SetAvailability("x:lamp", false);
            reg.ApplyState("x:lamp", new Dictionary<string, object?> { ["light:on_off"] = true }); // back online implicitly
        }, 3);
        var avail = events.OfType<AvailabilityChangedEvent>().ToList();
        Assert.Equal([false, true], avail.Select(a => a.Online));
        Assert.All(avail, a => Assert.True(a.OnlineChanged));
    }

    [Fact]
    public void Concurrent_updates_are_safe()
    {
        using var bus = new InMemoryEventBus();
        var reg = new DeviceRegistry(bus);
        reg.Upsert(Lamp(extra: Capability.Create("power", CapabilityKinds.Measurement, false)));
        Parallel.For(0, 10_000, i => reg.ApplyState("x:lamp", new Dictionary<string, object?> { ["power:measurement"] = (double)i }));
        Assert.IsType<double>(reg.Get("x:lamp")!.State["power:measurement"]);
    }

    [Fact]
    public async Task Stale_is_advisory_and_cleared_by_the_next_message()
    {
        using var bus = new InMemoryEventBus();
        var reg = new DeviceRegistry(bus);
        reg.Upsert(Lamp());
        var events = await Collect(bus, () => reg.SetStale("x:lamp", true), 1);
        var snap = reg.Get("x:lamp")!;
        Assert.True(snap.Stale);
        Assert.True(snap.Online);
        var evt = Assert.IsType<AvailabilityChangedEvent>(Assert.Single(events));
        Assert.True(evt.Online);
        Assert.True(evt.Stale);
        Assert.False(evt.OnlineChanged);   // not an online/offline transition: kept out of availability history

        reg.ApplyState("x:lamp", new Dictionary<string, object?> { ["light:on_off"] = true });
        Assert.False(reg.Get("x:lamp")!.Stale);
        reg.SetStale("x:lamp", true);
        reg.SetAvailability("x:lamp", true);   // an "online" availability message is a sign of life too
        Assert.False(reg.Get("x:lamp")!.Stale);
    }
}
