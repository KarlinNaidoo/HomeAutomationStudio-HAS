using System.Collections.Concurrent;
using System.Text.Json;
using HomeAutomation.Simulator;
using Microsoft.Extensions.Options;

namespace HomeAutomation.Sandbox.World;

public sealed record MdnsRecord(string DeviceId, string Host, string Ip, IReadOnlyList<string> Services, DateTimeOffset Since);

/// <summary>One entry in the live feed (serial line or MQTT packet), numbered so each UI client can follow it.</summary>
public sealed record FeedEntry(long Seq, string Kind, string DeviceId, string? Line, MqttTraffic? Packet);

/// <summary>Request body for adding or changing a device.</summary>
public sealed class DeviceDraft
{
    public string? Name { get; set; }
    public string? RoomId { get; set; }
    public string? Board { get; set; }
    public string? Firmware { get; set; }
    public List<PartConfig>? Parts { get; set; }
    public int? SupplyMa { get; set; }
    public double? SupplyVolts { get; set; }
    public string? SupplyKind { get; set; }
    public bool? Provisioned { get; set; }
    public string? WifiSsid { get; set; }
    public string? WifiPassword { get; set; }
}

/// <summary>
/// The sandbox world: the house, its physics, the virtual LAN (router, DHCP, mDNS) and every virtual device.
/// Persists the person's configuration to world.json.
/// </summary>
public sealed class SandboxWorld : IHostedService, IAsyncDisposable
{
    private readonly ILogger<SandboxWorld> _log;
    private readonly string _file;
    private readonly ConcurrentDictionary<string, VirtualDevice> _devices = new();
    private readonly ConcurrentDictionary<string, MdnsRecord> _mdns = new();
    private readonly ConcurrentDictionary<string, string> _leases = new();
    private readonly object _feedLock = new();
    private readonly LinkedList<FeedEntry> _feed = new();
    private long _seq;
    private readonly Random _rng = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _dirty;
    private int _nextIp = 100;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public SandboxWorld(IOptions<SandboxOptions> options, ILogger<SandboxWorld> log)
    {
        Options = options.Value;
        _log = log;
        Directory.CreateDirectory(Options.DataPath);
        _file = Path.Combine(Options.DataPath, "world.json");
        Config = Load() ?? DefaultWorld.Create();
        Env = new HouseEnvironment(Options.UtcOffsetHours, _rng);
        Env.SyncRooms(Config.Rooms);
        Env.SyncPeople(Config.People, Config.Rooms);
    }

    public SandboxOptions Options { get; }
    public WorldConfig Config { get; }
    public HouseEnvironment Env { get; }
    public IEnumerable<VirtualDevice> Devices => _devices.Values.OrderBy(d => d.Config.Name);
    public VirtualDevice? Device(string id) => _devices.GetValueOrDefault(id);
    public IReadOnlyCollection<MdnsRecord> Mdns => _mdns.Values.OrderBy(m => m.Host).ToList();
    public IReadOnlyDictionary<string, string> Leases => _leases;
    public long FeedHead => Interlocked.Read(ref _seq);
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    // ------------------------------------------------------------ persistence

    private WorldConfig? Load()
    {
        try
        {
            if (!File.Exists(_file)) return null;
            return JsonSerializer.Deserialize<WorldConfig>(File.ReadAllText(_file), JsonOptions);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not read {File}; starting from the default house", _file);
            return null;
        }
    }

    public void MarkDirty() => _dirty = true;

    private async Task SaveAsync()
    {
        _dirty = false;
        var tmp = _file + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(Config, JsonOptions)).ConfigureAwait(false);
        File.Move(tmp, _file, overwrite: true);
    }

    // ------------------------------------------------------------ services for devices

    public string Lease(string mac) => _leases.GetOrAdd(mac, _ => $"{Config.Network.Subnet}.{Interlocked.Increment(ref _nextIp) - 1}");

    public void MdnsRegister(string deviceId, string host, string ip, IReadOnlyList<string> services)
        => _mdns[deviceId] = new MdnsRecord(deviceId, host, ip, services, DateTimeOffset.UtcNow);

    public void MdnsRemove(string deviceId) => _mdns.TryRemove(deviceId, out _);

    public string? DeviceRoom(string deviceId) => _devices.GetValueOrDefault(deviceId)?.Config.RoomId;

    public void Nudge() { }

    public void OnSerial(string deviceId, string line) => AddFeed("serial", deviceId, line, null);

    public void OnTraffic(string deviceId, MqttTraffic t) => AddFeed("mqtt", deviceId, null, t);

    private void AddFeed(string kind, string deviceId, string? line, MqttTraffic? packet)
    {
        lock (_feedLock)
        {
            _feed.AddLast(new FeedEntry(++_seq, kind, deviceId, line, packet));
            while (_feed.Count > 4000) _feed.RemoveFirst();
        }
    }

    public IReadOnlyList<FeedEntry> FeedSince(long seq, int max = 600)
    {
        lock (_feedLock)
        {
            var list = new List<FeedEntry>();
            for (var n = _feed.Last; n is not null && n.Value.Seq > seq; n = n.Previous) list.Add(n.Value);
            list.Reverse();
            return list.Count > max ? list[^max..] : list;
        }
    }

    public IReadOnlyList<FeedEntry> RecentPackets(int max = 200)
    {
        lock (_feedLock) return _feed.Where(f => f.Kind == "mqtt").TakeLast(max).ToList();
    }

    // ------------------------------------------------------------ main loop

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var d in Config.Devices) StartDevice(d);
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        _log.LogInformation("Sandbox world started: {Rooms} rooms, {Devices} devices, broker {Host}:{Port}",
            Config.Rooms.Count, Config.Devices.Count, Options.MqttHost, Options.MqttPort);
        return Task.CompletedTask;
    }

    private void StartDevice(DeviceConfig d)
    {
        var vd = new VirtualDevice(d, this);
        if (_devices.TryAdd(d.Id, vd))
        {
            UpdateRssi(vd);
            vd.Start();
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var last = DateTimeOffset.UtcNow;
        var lastSave = last;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var now = DateTimeOffset.UtcNow;
            var dt = (now - last).TotalSeconds;
            last = now;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await TickAsync(dt, now).ConfigureAwait(false);
                if (_dirty && (now - lastSave).TotalSeconds > 1)
                {
                    lastSave = now;
                    await SaveAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "Sandbox tick failed");
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    /// <summary>One step of the world. Public so tests can drive time.</summary>
    public async Task TickAsync(double realSeconds, DateTimeOffset now)
    {
        Env.SyncRooms(Config.Rooms);
        Env.SyncPeople(Config.People, Config.Rooms);
        foreach (var r in Env.Rooms.Values) { r.ArtificialLux = 0; r.HeatWatts = 0; r.PumpOn = false; }
        foreach (var d in _devices.Values)
        {
            if (d.Config.Parts.Any(p => p.Drives == "geyser") && !Env.Geysers.ContainsKey(d.Config.Id))
            {
                var load = d.Config.Parts.First(p => p.Drives == "geyser").Options.GetValueOrDefault("loadWatts", 3000);
                Env.Geysers[d.Config.Id] = new GeyserState { ElementWatts = load };
            }
            UpdateRssi(d);
            d.ApplyEffects(Env);
        }
        foreach (var gone in Env.Geysers.Keys.Where(k => !_devices.ContainsKey(k)).ToList()) Env.Geysers.Remove(gone);
        Env.Step(realSeconds, Config, now);
        var sim = Config.Paused ? 0 : realSeconds * Config.Speed;
        await Task.WhenAll(_devices.Values.Select(d => SafeTick(d, realSeconds, sim, now))).ConfigureAwait(false);
    }

    private async Task SafeTick(VirtualDevice d, double real, double sim, DateTimeOffset now)
    {
        try { await d.TickAsync(Env, real, sim, now).ConfigureAwait(false); }
        catch (Exception ex) { _log.LogDebug(ex, "Device {Id} tick failed", d.Config.Id); }
    }

    private void UpdateRssi(VirtualDevice d)
    {
        var room = Config.Rooms.FirstOrDefault(r => r.Id == d.Config.RoomId);
        var net = Config.Network;
        var baseSignal = (room?.Signal ?? -60) - net.InterferenceDb;
        var jitter = net.Flaky ? _rng.Next(-12, 6) : _rng.Next(-2, 3);
        // Board antennas differ a little: the C6's PCB antenna is weaker than a DevKit's.
        var antenna = d.Config.Board switch { "esp32-c6" => -2, "esp8266-d1mini" => -3, "rpi-zero2w" => -4, _ => 0 };
        d.Rssi = Math.Clamp(baseSignal + jitter + antenna, -100, -20);
    }

    // ------------------------------------------------------------ mutations (from the API)

    public async Task<T> WithLockAsync<T>(Func<Task<T>> action)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = await action().ConfigureAwait(false);
            _dirty = true;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<T> WithLock<T>(Func<T> action) => WithLockAsync(() => Task.FromResult(action()));

    public (DeviceConfig? Device, string? Error) AddDevice(DeviceDraft draft)
    {
        var board = Catalog.Board(draft.Board ?? "");
        if (board is null) return (null, "Pick a board.");
        if (string.IsNullOrWhiteSpace(draft.Name)) return (null, "Give the device a name.");
        if (draft.RoomId is null || Config.Rooms.All(r => r.Id != draft.RoomId)) return (null, "Pick a room.");
        var firmware = draft.Firmware ?? board.Firmwares[0];
        var parts = draft.Parts ?? (board.IsProduct ? DefaultWorld.ProductParts(board.Id) : []);
        var d = new DeviceConfig
        {
            Id = "dev-" + Guid.NewGuid().ToString("N")[..8],
            Name = UniqueName(draft.Name.Trim()),
            RoomId = draft.RoomId,
            Board = board.Id,
            Firmware = firmware,
            Mac = DefaultWorld.NewMac(board.Id, _rng),
            Parts = parts,
            SupplyMa = draft.SupplyMa ?? (board.Family == "rpi" ? 2500 : 2000),
            SupplyVolts = draft.SupplyVolts ?? (board.IsProduct ? 230 : 5),
            SupplyKind = draft.SupplyKind ?? (board.IsProduct ? "mains" : "usb"),
            Provisioned = draft.Provisioned ?? true,
            WifiSsid = draft.Provisioned == false ? null : draft.WifiSsid ?? Config.Network.Ssid,
            WifiPassword = draft.Provisioned == false ? null : draft.WifiPassword ?? Config.Network.Password,
        };
        Config.Devices.Add(d);
        StartDevice(d);
        return (d, null);
    }

    public void AddExisting(DeviceConfig d)
    {
        Config.Devices.Add(d);
        StartDevice(d);
    }

    private string UniqueName(string name)
    {
        var candidate = name;
        for (var i = 2; Config.Devices.Any(d => DeviceDesign.NodeName(d) == DeviceDesign.NodeName(new DeviceConfig { Id = "", Name = candidate, RoomId = "", Mac = "", Board = "", Firmware = "esphome" })); i++)
            candidate = $"{name} {i}";
        return candidate;
    }

    public async Task<string?> UpdateDeviceAsync(string id, DeviceDraft draft)
    {
        if (!_devices.TryGetValue(id, out var vd)) return "Unknown device.";
        var d = vd.Config;
        var rewire = false;
        if (draft.RoomId is not null)
        {
            if (Config.Rooms.All(r => r.Id != draft.RoomId)) return "Unknown room.";
            d.RoomId = draft.RoomId;
        }
        if (draft.Parts is not null) { d.Parts = draft.Parts; rewire = true; }
        if (draft.SupplyMa is { } ma) d.SupplyMa = ma;
        if (draft.SupplyVolts is { } sv) d.SupplyVolts = sv;
        if (draft.SupplyKind is { } sk) d.SupplyKind = sk;
        if (draft.Firmware is { } fw && fw != d.Firmware) { d.Firmware = fw; rewire = true; }
        if (draft.WifiSsid is not null) { d.WifiSsid = draft.WifiSsid; rewire = true; }
        if (draft.WifiPassword is not null) { d.WifiPassword = draft.WifiPassword; rewire = true; }
        if (draft.Name is { } name && name.Trim() != d.Name)
        {
            // A new name changes the MQTT topics, so the old discovery is removed first (like a re-flash).
            if (vd.Firmware is { IsConnected: true } f) await f.ClearDiscoveryAsync().ConfigureAwait(false);
            d.Name = UniqueName(name.Trim());
            rewire = true;
        }
        if (rewire)
        {
            // Re-flashing: retire the old entities, then reboot into the new firmware.
            if (draft.Parts is not null && vd.Firmware is { IsConnected: true } f) await f.ClearDiscoveryAsync().ConfigureAwait(false);
            vd.Reboot();
        }
        return null;
    }

    public async Task<bool> RemoveDeviceAsync(string id)
    {
        if (!_devices.TryRemove(id, out var vd)) return false;
        if (vd.Firmware is { IsConnected: true } f)
        {
            try { await f.ClearDiscoveryAsync().ConfigureAwait(false); } catch { }
        }
        await vd.DisposeAsync().ConfigureAwait(false);
        Config.Devices.RemoveAll(d => d.Id == id);
        _mdns.TryRemove(id, out _);
        Env.Geysers.Remove(id);
        return true;
    }

    public string? AddRoom(RoomConfig room)
    {
        if (string.IsNullOrWhiteSpace(room.Name)) return "Give the room a name.";
        room.Id = "room-" + Guid.NewGuid().ToString("N")[..6];
        Config.Rooms.Add(room);
        Env.SyncRooms(Config.Rooms);
        return null;
    }

    public string? RemoveRoom(string id)
    {
        if (Config.Devices.Any(d => d.RoomId == id)) return "Move or remove the devices in this room first.";
        return Config.Rooms.RemoveAll(r => r.Id == id) > 0 ? null : "Unknown room.";
    }

    // ------------------------------------------------------------ shutdown

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch { } }
        if (_dirty) await SaveAsync().ConfigureAwait(false);
        foreach (var d in _devices.Values) await d.DisposeAsync().ConfigureAwait(false);
        _devices.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _cts?.Dispose();
    }
}
