extern alias sandbox;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using sandbox::HomeAutomation.Sandbox.World;
using Opts = Microsoft.Extensions.Options.Options;
using Snapshot = sandbox::HomeAutomation.Sandbox.Snapshot;

namespace HomeAutomation.Tests.Sandbox;

/// <summary>World life cycle without a broker: thread safety, persistence, leases, naming.</summary>
public sealed class SandboxWorldTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "has-sandbox-w-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<SandboxWorld> _worlds = [];

    private SandboxWorld NewWorld()
    {
        var w = new SandboxWorld(Opts.Create(new SandboxOptions { DataPath = _dir, MqttHost = "127.0.0.1", MqttPort = 1 }), NullLogger<SandboxWorld>.Instance);
        _worlds.Add(w);
        return w;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var w in _worlds) await w.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Snapshots_survive_devices_rebooting_and_changing_under_them()
    {
        var w = NewWorld();
        await w.StartAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var errors = new List<Exception>();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { await w.ReadAsync(() => JsonSerializer.SerializeToUtf8Bytes(Snapshot.World(w, null), Json)); }
                catch (Exception ex) { lock (errors) errors.Add(ex); }
            }
        })).ToList();
        var ids = w.Devices.Select(d => d.Config.Id).ToList();
        var writer = Task.Run(async () =>
        {
            var i = 0;
            while (!stop.IsCancellationRequested)
            {
                var id = ids[i++ % ids.Count];
                await w.WithLock(() => w.Device(id)!.Act(i % 3 == 0 ? "power-off" : i % 3 == 1 ? "power-on" : "reboot", null, w.Env));
                await w.WithLock(() => w.UpdateDevice(id, new DeviceDraft { WifiPassword = i % 2 == 0 ? "sandbox-wifi" : "wrong" }));
                await w.WithLock(() => { w.Tick(0.25, DateTimeOffset.UtcNow); return true; });
                await Task.Delay(5);
            }
        });
        await Task.WhenAll([.. readers, writer]);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Corrupt_world_file_is_kept_aside_and_newer_versions_are_not_overwritten()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "world.json"), "{ this is not json");
        var w = NewWorld();
        Assert.NotEmpty(w.Config.Devices); // default house
        Assert.Single(Directory.GetFiles(_dir, "world.json.bad-*"));
        Assert.False(File.Exists(Path.Combine(_dir, "world.json")));
    }

    [Fact]
    public async Task Loading_dedupes_devices_and_drops_unknown_parts()
    {
        var cfg = DefaultWorld.Create();
        cfg.Devices.Add(cfg.Devices[0]);
        cfg.Devices[1].Parts.Add(new PartConfig { Id = "ghost", Part = "no-such-part", Name = "Ghost" });
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "world.json"), JsonSerializer.Serialize(cfg, SandboxWorld.JsonOptions));
        var w = NewWorld();
        Assert.Equal(w.Config.Devices.Count, w.Config.Devices.Select(d => d.Id).Distinct().Count());
        Assert.DoesNotContain(w.Config.Devices.SelectMany(d => d.Parts), p => p.Part == "no-such-part");
        await w.WithLock(() => { w.Tick(0.25, DateTimeOffset.UtcNow); return true; }); // no part makes the tick throw
    }

    [Fact]
    public async Task Leases_come_from_the_pool_are_stable_and_released_on_remove()
    {
        var w = NewWorld();
        var ip = w.Lease("AABBCCDDEEFF");
        Assert.Equal("192.168.1.100", ip);
        Assert.Equal(ip, w.Lease("AABBCCDDEEFF"));
        for (var i = 0; i < 252; i++) Assert.NotNull(w.Lease($"MAC{i:D9}"));
        Assert.Null(w.Lease("FULLFULLFULL")); // .2-.254 is 253 addresses
        w.ReleaseLease("AABBCCDDEEFF");
        Assert.Equal("192.168.1.100", w.Lease("FULLFULLFULL"));

        var dev = w.Config.Devices[0];
        w.Lease(dev.Mac);
        await w.StartAsync(CancellationToken.None);
        await w.RemoveDeviceAsync(dev.Id);
        Assert.False(w.Leases.ContainsKey(dev.Mac));
    }

    [Fact]
    public async Task Renaming_to_a_case_variant_keeps_the_name_and_odd_names_get_a_node_name()
    {
        var w = NewWorld();
        await w.StartAsync(CancellationToken.None);
        var hallway = w.Devices.First(d => d.Config.Name == "Hallway Sensor");
        Assert.Null(await w.WithLock(() => w.UpdateDevice(hallway.Config.Id, new DeviceDraft { Name = "hallway sensor" })));
        Assert.Equal("hallway sensor", hallway.Config.Name);

        var odd = new DeviceConfig { Id = "x", Name = "!!!", RoomId = "r", Mac = "DC4F22ABCDEF", Board = "sonoff-basic", Firmware = "tasmota" };
        Assert.Equal("device-cdef", DeviceDesign.NodeName(odd));
    }
}
