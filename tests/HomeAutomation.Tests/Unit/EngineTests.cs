using HomeAutomation.Core.Adapters;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;
using HomeAutomation.Core.Model;

namespace HomeAutomation.Tests.Unit;

public class EngineTests
{
    private sealed class Adapter(Func<DeviceCommand, Task<CommandResult>>? exec = null, bool failStart = false) : IDeviceAdapter
    {
        public string Id { get; init; } = "a";
        public IAdapterContext Ctx = null!;
        public Task StartAsync(IAdapterContext context, CancellationToken ct)
        {
            Ctx = context;
            return failStart ? throw new InvalidOperationException("no radio") : Task.CompletedTask;
        }
        public Task<CommandResult> ExecuteAsync(DeviceCommand c, DeviceDescriptor d, CancellationToken ct) => exec?.Invoke(c) ?? Task.FromResult(CommandResult.Ok);
        public AdapterHealth GetHealth() => AdapterHealth.Healthy(1);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<(HomeEngine, Adapter)> Setup(Adapter a)
    {
        var bus = new InMemoryEventBus();
        var engine = new HomeEngine(bus, new DeviceRegistry(bus));
        await engine.AddAdapterAsync(a);
        await a.Ctx.DeviceDiscoveredAsync(new DeviceDescriptor
        {
            Id = "a:1", Name = "D", AdapterId = "a",
            Capabilities = [Capability.Create("l", CapabilityKinds.OnOff, true), Capability.Create("t", CapabilityKinds.Measurement, false)],
        });
        return (engine, a);
    }

    [Fact]
    public async Task Rejects_invalid_commands_before_reaching_the_adapter()
    {
        var calls = 0;
        var (engine, _) = await Setup(new Adapter(_ => { calls++; return Task.FromResult(CommandResult.Ok); }));
        Assert.Contains("unknown device", (await engine.ExecuteAsync(new DeviceCommand("a:2", "l:on_off", true), "t")).Error);
        Assert.Contains("unknown capability", (await engine.ExecuteAsync(new DeviceCommand("a:1", "x", true), "t")).Error);
        Assert.Contains("read-only", (await engine.ExecuteAsync(new DeviceCommand("a:1", "t:measurement", 1.0), "t")).Error);
        Assert.False((await engine.ExecuteAsync(new DeviceCommand("a:1", "l:on_off", 42.0), "t")).Success);
        Assert.Equal(0, calls);
        Assert.True((await engine.ExecuteAsync(new DeviceCommand("a:1", "l:on_off", true), "t")).Success);
        Assert.Equal(1, calls);
    }

    private sealed class ReannouncingAdapter : IDeviceAdapter
    {
        public string Id => "a";
        public IAdapterContext Ctx = null!;
        public Task StartAsync(IAdapterContext context, CancellationToken ct) { Ctx = context; return Task.CompletedTask; }
        public Task<CommandResult> ExecuteAsync(DeviceCommand c, DeviceDescriptor d, CancellationToken ct) => Task.FromResult(CommandResult.Ok);
        public AdapterHealth GetHealth() => AdapterHealth.Healthy(1);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        // A message from the device arrives while the adapter is forgetting it: the device announces itself again.
        public async Task ForgetAsync(string deviceId, CancellationToken ct)
            => await Ctx.DeviceDiscoveredAsync(new DeviceDescriptor { Id = deviceId, Name = "D again", AdapterId = "a", Capabilities = [] });
    }

    [Fact]
    public async Task Forget_keeps_a_device_that_reannounced_itself_meanwhile()
    {
        var bus = new InMemoryEventBus();
        var engine = new HomeEngine(bus, new DeviceRegistry(bus));
        var a = new ReannouncingAdapter();
        await engine.AddAdapterAsync(a);
        await a.Ctx.DeviceDiscoveredAsync(new DeviceDescriptor { Id = "a:1", Name = "D", AdapterId = "a", Capabilities = [] });
        Assert.True(await engine.ForgetDeviceAsync("a:1"));
        Assert.Equal("D again", engine.Registry.Get("a:1")?.Descriptor.Name);
    }

    [Fact]
    public async Task Offline_device_rejects_commands()
    {
        var (engine, a) = await Setup(new Adapter());
        await a.Ctx.AvailabilityChangedAsync("a:1", false);
        Assert.Equal("device is offline", (await engine.ExecuteAsync(new DeviceCommand("a:1", "l:on_off", true), "t")).Error);
    }

    [Fact]
    public async Task Toggle_inverts_current_state()
    {
        object? sent = null;
        var (engine, a) = await Setup(new Adapter(c => { sent = c.Value; return Task.FromResult(CommandResult.Ok); }));
        await a.Ctx.StateChangedAsync("a:1", new Dictionary<string, object?> { ["l:on_off"] = true });
        await engine.ExecuteAsync(new DeviceCommand("a:1", "l:on_off", "toggle"), "t");
        Assert.Equal(false, sent);
    }

    [Fact]
    public async Task Hanging_or_throwing_adapter_is_contained()
    {
        var (engine, _) = await Setup(new Adapter(_ => throw new IOException("serial port gone")));
        var r = await engine.ExecuteAsync(new DeviceCommand("a:1", "l:on_off", true), "t");
        Assert.StartsWith("adapter error", r.Error);

        var (engine2, _) = await Setup(new Adapter(async c => { await Task.Delay(Timeout.Infinite, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)); return CommandResult.Ok; }));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r2 = await engine2.ExecuteAsync(new DeviceCommand("a:1", "l:on_off", true), "t");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8));
        Assert.False(r2.Success);
    }

    [Fact]
    public async Task Failing_adapter_start_is_reported_without_affecting_others()
    {
        var bus = new InMemoryEventBus();
        var engine = new HomeEngine(bus, new DeviceRegistry(bus));
        await engine.AddAdapterAsync(new Adapter(failStart: true) { Id = "broken" });
        await engine.AddAdapterAsync(new Adapter { Id = "ok" });
        var health = engine.Health();
        Assert.Equal(HealthStatus.Unhealthy, health["broken"].Status);
        Assert.Equal(HealthStatus.Healthy, health["ok"].Status);
    }

    [Fact]
    public async Task Adapter_cannot_register_devices_for_another_adapter()
    {
        var (_, a) = await Setup(new Adapter());
        await Assert.ThrowsAsync<ArgumentException>(async () => await a.Ctx.DeviceDiscoveredAsync(new DeviceDescriptor
        {
            Id = "b:1", Name = "x", AdapterId = "b", Capabilities = [],
        }));
    }
}
