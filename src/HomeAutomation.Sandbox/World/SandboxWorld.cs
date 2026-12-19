using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeAutomation.Simulator;
using Microsoft.Extensions.Options;

namespace HomeAutomation.Sandbox.World;

public sealed record MdnsRecord(string DeviceId, string Host, string Ip, IReadOnlyList<string> Services, DateTimeOffset Since);

/// <summary>One entry in the live feed (serial line or MQTT packet), numbered so each UI client can follow it.</summary>
public sealed record FeedEntry(long Seq, string Kind, string DeviceId, string? Line, MqttTraffic? Packet)
{
    /// <summary>Real time (UTC) the line or packet was seen.</summary>
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>The simulated clock at that moment (the same clock as the world's simTime).</summary>
    public DateTimeOffset SimAt { get; init; }
}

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
/// <remarks>
/// Threading: the world lock (<see cref="WithLockAsync{T}"/>) serialises the tick, API mutations and snapshots. Nothing
/// awaits network I/O while holding it: devices queue their MQTT work and send it from their own pump.
/// </remarks>
public sealed partial class SandboxWorld : IHostedService, IAsyncDisposable
{
    private readonly ILogger<SandboxWorld> _log;
    private readonly string _file;
    private readonly ConcurrentDictionary<string, VirtualDevice> _devices = new();
    private readonly ConcurrentDictionary<string, MdnsRecord> _mdns = new();
    private readonly object _leaseLock = new();
    private readonly object _feedLock = new();
    private readonly LinkedList<FeedEntry> _feed = new();
    private long _seq;
    private readonly Random _rng = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _dirty;
    // Set when world.json exists but couldn't be read (or moved aside): saving would overwrite the person's file.
    private volatile bool _saveDisabled;
    private int _saveFailures;
    private DateTimeOffset _nextSaveAt = DateTimeOffset.MinValue;
    private long _simTicks;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static readonly IReadOnlyList<string> SupplyKinds = ["usb", "psu", "mains", "battery"];
    public static readonly IReadOnlyList<string> DrivesKinds = ["light", "heater", "pump", "geyser", "appliance"];

    /// <summary>Allowed range for each numeric part option (anything else is clamped to +/-1e6).</summary>
    private static readonly Dictionary<string, (double Min, double Max)> OptionRanges = new()
    {
        ["leds"] = (1, 2000), ["perMeter"] = (1, 200), ["feeds"] = (0, 64), ["dataWireM"] = (0, 100), ["feedWireM"] = (0.1, 50),
        ["ohmPerM"] = (0.01, 2), ["loadWatts"] = (0, 10000), ["ratingA"] = (0.1, 100), ["lampLux"] = (0, 100000),
        ["holdSeconds"] = (0, 3600), ["interval"] = (1, 86400), ["water"] = (0, 1), ["viaContactor"] = (0, 1),
    };

    public SandboxWorld(IOptions<SandboxOptions> options, ILogger<SandboxWorld> log)
    {
        Options = options.Value;
        _log = log;
        Directory.CreateDirectory(Options.DataPath);
        _file = Path.Combine(Options.DataPath, "world.json");
        Config = Load() ?? DefaultWorld.Create();
        Normalize(Config);
        _dirty = true; // save once: repairs from Normalize and the current version stamp reach the file
        Env = new HouseEnvironment(Options.UtcOffsetHours, _rng);
        _simTicks = Env.SimNow.UtcTicks;
        Env.SyncRooms(Config.Rooms);
        Env.SyncPeople(Config.People, Config.Rooms);
    }

    public SandboxOptions Options { get; }
    public WorldConfig Config { get; }
    public HouseEnvironment Env { get; }
    public IEnumerable<VirtualDevice> Devices => _devices.Values.OrderBy(d => d.Config.Name);
    public VirtualDevice? Device(string id) => _devices.GetValueOrDefault(id);
    public IReadOnlyCollection<MdnsRecord> Mdns => _mdns.Values.OrderBy(m => m.Host).ToList();

    /// <summary>A copy of the DHCP leases (MAC -> IP).</summary>
    public IReadOnlyDictionary<string, string> Leases
    {
        get { lock (_leaseLock) return new Dictionary<string, string>(Config.Leases); }
    }

    public long FeedHead => Interlocked.Read(ref _seq);

    /// <summary>True when world.json couldn't be read or moved aside, so the sandbox won't overwrite it.</summary>
    public bool SavingDisabled => _saveDisabled;

    /// <summary>The simulated clock, readable from any thread (updated every tick).</summary>
    public DateTimeOffset SimClock => new DateTimeOffset(Interlocked.Read(ref _simTicks), TimeSpan.Zero).ToOffset(TimeSpan.FromHours(Options.UtcOffsetHours));
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    // ------------------------------------------------------------ persistence

    private WorldConfig? Load()
    {
        if (!File.Exists(_file)) return null;
        string text;
        try
        {
            text = File.ReadAllText(_file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Transient (locked, permissions, disk): keep the file where it is and don't overwrite it this run.
            _saveDisabled = true;
            _log.LogError(ex, "Could not read {File}; starting from the default house WITHOUT saving so the file isn't overwritten", _file);
            return null;
        }
        string? problem;
        try
        {
            var w = JsonSerializer.Deserialize<WorldConfig>(text, JsonOptions);
            if (w is not null && w.Version <= WorldConfig.CurrentVersion) return w;
            problem = w is null ? "it is empty" : $"it is version {w.Version}, newer than this sandbox ({WorldConfig.CurrentVersion})";
        }
        catch (JsonException ex)
        {
            problem = ex.Message;
        }
        // Keep the unreadable file for the person instead of overwriting it with the default house.
        var aside = $"{_file}.bad-{DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        try
        {
            File.Move(_file, aside);
            _log.LogWarning("Could not use {File} ({Problem}); moved it to {Aside} and started from the default house", _file, problem, aside);
        }
        catch (Exception ex)
        {
            _saveDisabled = true;
            _log.LogError(ex, "Could not use {File} ({Problem}) and could not move it aside; saving is off so it isn't overwritten", _file, problem);
        }
        return null;
    }

    [GeneratedRegex("^[0-9A-Fa-f]{12}$")]
    private static partial Regex MacPattern();

    /// <summary>
    /// Repairs a loaded world so a hand-edited or damaged world.json can't crash the host: unique device ids, names and
    /// MACs, known boards and parts, valid part ids/names, supported firmware, clamped values, and leases that belong to
    /// a device with no IP handed out twice.
    /// </summary>
    private void Normalize(WorldConfig w)
    {
        w.Network ??= new NetworkConfig();
        w.Rooms ??= [];
        w.Devices ??= [];
        w.Leases ??= [];
        w.Rooms.RemoveAll(r => r is null || string.IsNullOrWhiteSpace(r.Id));
        foreach (var r in w.Rooms)
        {
            if (string.IsNullOrWhiteSpace(r.Name)) r.Name = "Room";
            ClampRoom(r);
        }
        var ids = new HashSet<string>();
        var macs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keep = new List<DeviceConfig>();
        foreach (var d in w.Devices)
        {
            if (d is null || string.IsNullOrWhiteSpace(d.Id) || !ids.Add(d.Id)) { _log.LogWarning("Dropping a duplicate or unnamed device ({Id}) from world.json", d?.Id); continue; }
            var board = Catalog.Board(d.Board ?? "");
            if (board is null) { _log.LogWarning("Dropping device {Name}: unknown board '{Board}'", d.Name, d.Board); continue; }
            if (string.IsNullOrWhiteSpace(d.Name)) { d.Name = $"{board.Name} {d.Id[^Math.Min(4, d.Id.Length)..]}"; _log.LogWarning("Device {Id} had no name; called it {Name}", d.Id, d.Name); }
            d.Name = d.Name.Trim();
            if (d.Name.Length > 64) d.Name = d.Name[..64];
            if (d.Mac is null || !MacPattern().IsMatch(d.Mac) || !macs.Add(d.Mac))
            {
                var old = d.Mac;
                do d.Mac = DefaultWorld.NewMac(board.Id, _rng); while (!macs.Add(d.Mac));
                _log.LogWarning("Device {Name} had a missing, invalid or duplicate MAC ({Old}); gave it {Mac}", d.Name, old, d.Mac);
            }
            if (d.RoomId is null || w.Rooms.All(r => r.Id != d.RoomId)) d.RoomId = w.Rooms.FirstOrDefault()?.Id ?? d.RoomId ?? "";
            if (d.Firmware is null || !board.Firmwares.Contains(d.Firmware)) d.Firmware = board.Firmwares[0];
            RepairParts(d, board);
            ClampSupply(d);
            if (!double.IsFinite(d.EnergyKwh) || d.EnergyKwh < 0) d.EnergyKwh = 0;
            keep.Add(d);
        }
        w.Devices.Clear();
        w.Devices.AddRange(keep);

        var ips = new HashSet<string>();
        foreach (var (mac, ip) in w.Leases.ToList())
            if (!macs.Contains(mac) || keep.All(d => d.Mac != mac) || string.IsNullOrWhiteSpace(ip) || !ips.Add(ip))
                w.Leases.Remove(mac);
    }

    /// <summary>Drops unknown parts and repairs ids, names, pins and options so <see cref="CheckParts"/> accepts them.</summary>
    private void RepairParts(DeviceConfig d, BoardSpec board)
    {
        d.Parts ??= [];
        foreach (var p in d.Parts.Where(p => p is null || Catalog.Part(p.Part ?? "") is null))
            _log.LogWarning("Device {Name}: dropping unknown part '{Part}'", d.Name, p?.Part);
        d.Parts.RemoveAll(p => p is null || Catalog.Part(p.Part ?? "") is null);
        if (board.IsProduct) d.Parts.RemoveAll(p => Catalog.Part(p.Part)!.Interface != PartInterface.Relay);
        if (d.Parts.Count > 32) d.Parts.RemoveRange(32, d.Parts.Count - 32);
        var partIds = new HashSet<string>();
        foreach (var p in d.Parts)
        {
            var spec = Catalog.Part(p.Part)!;
            p.Name = string.IsNullOrWhiteSpace(p.Name) ? spec.Name : p.Name.Trim();
            if (p.Name.Length > 64) p.Name = p.Name[..64];
            if (p.Id is null || !PartIdPattern().IsMatch(p.Id) || partIds.Contains(p.Id))
            {
                var stem = DeviceDesign.Slug(p.Name);
                if (!char.IsAsciiLetterLower(stem[0])) stem = "p_" + stem;
                if (stem.Length > 36) stem = stem[..36];
                var id = stem;
                for (var i = 2; partIds.Contains(id); i++) id = $"{stem}_{i}";
                p.Id = id;
            }
            partIds.Add(p.Id);
            p.Pins = (p.Pins ?? []).Where(kv => kv.Value is not null && kv.Key.Length <= 16 && kv.Value.Length <= 16).Take(8).ToDictionary(kv => kv.Key, kv => kv.Value);
            p.Options = (p.Options ?? []).Where(kv => kv.Key.Length <= 32).Take(16).ToDictionary(kv => kv.Key, kv => kv.Value);
            if (p.Drives is not null && !DrivesKinds.Contains(p.Drives)) p.Drives = null;
        }
        if (CheckParts(d.Parts, board) is { } error)
        {
            _log.LogWarning("Device {Name}: its parts still don't check out ({Error}); removing them", d.Name, error);
            d.Parts.Clear();
        }
    }

    public void MarkDirty() => _dirty = true;

    /// <summary>Serialises the configuration under the world lock (callers hold it) and writes it afterwards.</summary>
    private string SerializeConfig()
    {
        Config.Version = WorldConfig.CurrentVersion; // stamped only when saving
        lock (_leaseLock) return JsonSerializer.Serialize(Config, JsonOptions);
    }

    private async Task WriteAsync(string json)
    {
        var tmp = _file + ".tmp";
        await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
        File.Move(tmp, _file, overwrite: true);
    }

    /// <summary>Saves if anything changed. Takes the world lock only to serialise.</summary>
    private async Task SaveIfDirtyAsync(CancellationToken ct)
    {
        if (!_dirty || _saveDisabled) return;
        string json;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Cleared before serialising: a change made while the file is written marks it dirty again.
            _dirty = false;
            json = SerializeConfig();
        }
        finally
        {
            _gate.Release();
        }
        try
        {
            await WriteAsync(json).ConfigureAwait(false);
        }
        catch
        {
            _dirty = true;
            throw;
        }
    }

    // ------------------------------------------------------------ services for devices

    /// <summary>DHCP: the device's existing lease, or the next free address in .2-.254 (from .100 up first). Null when the pool is full.</summary>
    public string? Lease(string mac)
    {
        lock (_leaseLock)
        {
            if (Config.Leases.TryGetValue(mac, out var ip)) return ip;
            var taken = Config.Leases.Values.ToHashSet();
            foreach (var host in Enumerable.Range(100, 155).Concat(Enumerable.Range(2, 98)))
            {
                var candidate = $"{Config.Network.Subnet}.{host}";
                if (taken.Contains(candidate)) continue;
                Config.Leases[mac] = candidate;
                _dirty = true;
                return candidate;
            }
            return null;
        }
    }

    public void ReleaseLease(string mac)
    {
        lock (_leaseLock)
            if (Config.Leases.Remove(mac)) _dirty = true;
    }

    public void MdnsRegister(string deviceId, string host, string ip, IReadOnlyList<string> services)
        => _mdns[deviceId] = new MdnsRecord(deviceId, host, ip, services, DateTimeOffset.UtcNow);

    public void MdnsRemove(string deviceId) => _mdns.TryRemove(deviceId, out _);

    public string? DeviceRoom(string deviceId) => _devices.GetValueOrDefault(deviceId)?.Config.RoomId;

    public void Nudge() { }

    public void OnSerial(string deviceId, string line) => AddFeed("serial", deviceId, line, null);

    public void OnTraffic(string deviceId, MqttTraffic t) => AddFeed("mqtt", deviceId, null, t with { SimAt = SimClock });

    private void AddFeed(string kind, string deviceId, string? line, MqttTraffic? packet)
    {
        var sim = SimClock;
        lock (_feedLock)
        {
            _feed.AddLast(new FeedEntry(++_seq, kind, deviceId, line, packet) { At = packet?.At ?? DateTimeOffset.UtcNow, SimAt = sim });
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
        var lastEnergy = last;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var now = DateTimeOffset.UtcNow;
            var dt = (now - last).TotalSeconds;
            last = now;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Tick(dt, now);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "Sandbox tick failed");
            }
            finally
            {
                _gate.Release();
            }

            // Energy counters creep up every tick; persist them once a minute.
            if ((now - lastEnergy).TotalSeconds > 60) { lastEnergy = now; _dirty = true; }
            if (_dirty && !_saveDisabled && (now - lastSave).TotalSeconds > 1 && now >= _nextSaveAt)
            {
                lastSave = now;
                try
                {
                    await SaveIfDirtyAsync(ct).ConfigureAwait(false);
                    if (_saveFailures > 0) _log.LogInformation("Saving {File} works again", _file);
                    _saveFailures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Log the first failure, then back off (2, 4, 8 ... up to 300 s) instead of failing every second.
                    _saveFailures++;
                    if (_saveFailures == 1) _log.LogError(ex, "Could not save {File}; retrying with back-off", _file);
                    else _log.LogDebug(ex, "Still can't save {File} (attempt {Attempt})", _file, _saveFailures);
                    _nextSaveAt = now.AddSeconds(Math.Min(300, Math.Pow(2, Math.Min(_saveFailures, 9))));
                }
            }
        }
    }

    /// <summary>One step of the world (caller holds the world lock). Public so tests can drive time.</summary>
    public void Tick(double realSeconds, DateTimeOffset now)
    {
        Env.SyncRooms(Config.Rooms);
        Env.SyncPeople(Config.People, Config.Rooms);
        foreach (var r in Env.Rooms.Values) { r.ArtificialLux = 0; r.HeatWatts = 0; r.PumpOn = false; }
        foreach (var d in _devices.Values)
        {
            try
            {
                if (d.Config.Parts.FirstOrDefault(p => p.Drives == "geyser") is { } gp && !Env.Geysers.ContainsKey(d.Config.Id))
                    Env.Geysers[d.Config.Id] = new GeyserState { ElementWatts = DeviceDesign.Option(gp, Catalog.Part(gp.Part), "loadWatts", 3000) };
                UpdateRssi(d);
                d.ApplyEffects(Env);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Device {Id} effects failed", d.Config.Id);
            }
        }
        foreach (var gone in Env.Geysers.Keys.Where(k => !_devices.ContainsKey(k)).ToList()) Env.Geysers.Remove(gone);
        Env.Step(realSeconds, Config, now);
        Interlocked.Exchange(ref _simTicks, Env.SimNow.UtcTicks);
        var sim = Config.Paused ? 0 : realSeconds * Config.Speed;
        foreach (var d in _devices.Values)
        {
            try { d.Tick(Env, realSeconds, sim, now); }
            catch (Exception ex) { _log.LogDebug(ex, "Device {Id} tick failed", d.Config.Id); }
        }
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

    // ------------------------------------------------------------ locking

    /// <summary>Runs a mutation under the world lock and marks the world for saving.</summary>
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

    /// <summary>Reads (and serialises) world state under the world lock without marking it dirty.</summary>
    public async Task<T> ReadAsync<T>(Func<T> read, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return read(); }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------ validation of API input

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$")]
    private static partial Regex PartIdPattern();

    private static void ClampOptions(Dictionary<string, double> options)
    {
        foreach (var key in options.Keys.ToList())
        {
            var v = options[key];
            if (!double.IsFinite(v)) { options.Remove(key); continue; }
            var (min, max) = OptionRanges.GetValueOrDefault(key, (-1e6, 1e6));
            options[key] = Math.Clamp(v, min, max);
        }
    }

    private static void ClampSupply(DeviceConfig d)
    {
        d.SupplyMa = Math.Clamp(d.SupplyMa, 1, 100_000);
        d.SupplyVolts = double.IsFinite(d.SupplyVolts) ? Math.Clamp(d.SupplyVolts, 1, 400) : 5;
        if (!SupplyKinds.Contains(d.SupplyKind)) d.SupplyKind = "usb";
    }

    private static void ClampRoom(RoomConfig r)
    {
        r.Signal = Math.Clamp(r.Signal, -100, -30);
        r.Insulation = double.IsFinite(r.Insulation) ? Math.Clamp(r.Insulation, 0, 1) : 0.6;
        r.WindowLux = double.IsFinite(r.WindowLux) ? Math.Clamp(r.WindowLux, 0, 100000) : 350;
        r.W = Math.Clamp(r.W, 1, 48);
        r.H = Math.Clamp(r.H, 1, 48);
        r.X = Math.Clamp(r.X, -48, 96);
        r.Y = Math.Clamp(r.Y, -48, 96);
    }

    /// <summary>Checks the parts of a draft against the parts library and clamps their options. Null when fine.</summary>
    public static string? CheckParts(List<PartConfig> parts, BoardSpec board)
    {
        if (parts.Count > 32) return "A device can have at most 32 parts.";
        var ids = new HashSet<string>();
        foreach (var p in parts)
        {
            if (p is null) return "Empty part.";
            if (string.IsNullOrEmpty(p.Id) || !PartIdPattern().IsMatch(p.Id)) return $"Part id '{p.Id}' must start with a letter and use only a-z, 0-9 and _ (up to 40 characters).";
            if (!ids.Add(p.Id)) return $"Two parts share the id '{p.Id}'.";
            if (Catalog.Part(p.Part ?? "") is not { } spec) return $"Unknown part '{p.Part}'.";
            if (board.IsProduct && spec.Interface != PartInterface.Relay) return $"{board.Name} is a finished product: it only has relays.";
            if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 64) return $"Give part '{p.Id}' a name (up to 64 characters).";
            p.Name = p.Name.Trim();
            p.Pins ??= [];
            p.Options ??= [];
            if (p.Pins.Count > 8 || p.Pins.Any(kv => kv.Key.Length > 16 || (kv.Value?.Length ?? 0) > 16)) return $"Part '{p.Id}' has too many or too long pin entries.";
            if (p.Options.Count > 16 || p.Options.Keys.Any(k => k.Length > 32)) return $"Part '{p.Id}' has too many options.";
            if (p.Drives is not null && !DrivesKinds.Contains(p.Drives)) return $"'{p.Drives}' isn't something a relay can drive ({string.Join(", ", DrivesKinds)}).";
            ClampOptions(p.Options);
        }
        return null;
    }

    private static string? CheckSupply(DeviceDraft draft)
    {
        if (draft.SupplyMa is { } ma && ma is < 1 or > 100_000) return "Supply current must be between 1 mA and 100 A.";
        if (draft.SupplyVolts is { } v && (!double.IsFinite(v) || v is < 1 or > 400)) return "Supply voltage must be between 1 and 400 V.";
        if (draft.SupplyKind is { } k && !SupplyKinds.Contains(k)) return $"Supply kind must be one of {string.Join(", ", SupplyKinds)}.";
        return null;
    }

    public static string? CheckText(DeviceDraft draft)
    {
        if (draft.Name is { Length: > 64 }) return "Keep the name under 64 characters.";
        if (draft.WifiSsid is { Length: > 32 }) return "A Wi-Fi network name is at most 32 characters.";
        if (draft.WifiPassword is { Length: > 64 }) return "A Wi-Fi password is at most 64 characters.";
        return null;
    }

    // ------------------------------------------------------------ mutations (from the API, under the world lock)

    public (DeviceConfig? Device, string? Error) AddDevice(DeviceDraft draft)
    {
        var board = Catalog.Board(draft.Board ?? "");
        if (board is null) return (null, "Pick a board.");
        if (string.IsNullOrWhiteSpace(draft.Name)) return (null, "Give the device a name.");
        if (draft.RoomId is null || Config.Rooms.All(r => r.Id != draft.RoomId)) return (null, "Pick a room.");
        if ((CheckText(draft) ?? CheckSupply(draft)) is { } bad) return (null, bad);
        var firmware = draft.Firmware ?? board.Firmwares[0];
        if (!board.Firmwares.Contains(firmware))
            return (null, $"{board.Name} can't run {DeviceDesign.FirmwareName(firmware)}. Supported: {string.Join(", ", board.Firmwares.Select(DeviceDesign.FirmwareName))}.");
        var parts = draft.Parts ?? (board.IsProduct ? DefaultWorld.ProductParts(board.Id) : []);
        if (CheckParts(parts, board) is { } partError) return (null, partError);
        var d = new DeviceConfig
        {
            Id = "dev-" + Guid.NewGuid().ToString("N")[..8],
            Name = UniqueName(draft.Name.Trim(), null),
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

    /// <summary>A name whose node name no other device uses (the device itself excluded, so renaming "lamp" to "Lamp" is fine).</summary>
    private string UniqueName(string name, string? selfId)
    {
        static string Node(string n) => DeviceDesign.NodeName(new DeviceConfig { Id = "", Name = n, RoomId = "", Mac = "", Board = "", Firmware = "esphome" });
        var candidate = name;
        for (var i = 2; Config.Devices.Any(d => d.Id != selfId && Node(d.Name) == Node(candidate)); i++)
            candidate = $"{name} {i}";
        return candidate;
    }

    public Task<string?> UpdateDeviceAsync(string id, DeviceDraft draft) => Task.FromResult(UpdateDevice(id, draft));

    public string? UpdateDevice(string id, DeviceDraft draft)
    {
        if (!_devices.TryGetValue(id, out var vd)) return "Unknown device.";
        var d = vd.Config;
        var board = Catalog.Board(d.Board) ?? Catalog.Boards[0];
        // Validate everything before changing anything.
        if (draft.RoomId is not null && Config.Rooms.All(r => r.Id != draft.RoomId)) return "Unknown room.";
        if ((CheckText(draft) ?? CheckSupply(draft)) is { } bad) return bad;
        if (draft.Firmware is { } fwCheck && !board.Firmwares.Contains(fwCheck))
            return $"{board.Name} can't run {DeviceDesign.FirmwareName(fwCheck)}. Supported: {string.Join(", ", board.Firmwares.Select(DeviceDesign.FirmwareName))}.";
        if (draft.Parts is not null && CheckParts(draft.Parts, board) is { } partError) return partError;
        if (draft.Name is not null && string.IsNullOrWhiteSpace(draft.Name)) return "Give the device a name.";

        var rewire = false;
        var reflash = false;
        if (draft.RoomId is not null) d.RoomId = draft.RoomId;
        if (draft.Parts is not null) { d.Parts = draft.Parts; rewire = reflash = true; }
        if (draft.SupplyMa is { } ma) d.SupplyMa = ma;
        if (draft.SupplyVolts is { } sv) d.SupplyVolts = sv;
        if (draft.SupplyKind is { } sk) d.SupplyKind = sk;
        if (draft.Firmware is { } fw && fw != d.Firmware) { d.Firmware = fw; rewire = reflash = true; }
        if (draft.WifiSsid is not null) { d.WifiSsid = draft.WifiSsid; rewire = true; }
        if (draft.WifiPassword is not null) { d.WifiPassword = draft.WifiPassword; rewire = true; }
        if (draft.Name is { } name && name.Trim() != d.Name)
        {
            // A new name changes the MQTT topics, so the old discovery is removed first (like a re-flash).
            d.Name = UniqueName(name.Trim(), d.Id);
            rewire = reflash = true;
        }
        vd.DesignChanged();
        if (reflash) vd.ClearDiscoveryThenReboot(); // retire the old entities, then reboot into the new firmware
        else if (rewire) vd.Reboot();
        return null;
    }

    /// <summary>Removes a device from the world (caller holds the lock). Tear it down with <see cref="TeardownAsync"/> after releasing the lock.</summary>
    public VirtualDevice? RemoveDevice(string id)
    {
        if (!_devices.TryRemove(id, out var vd)) return null;
        Config.Devices.RemoveAll(d => d.Id == id);
        _mdns.TryRemove(id, out _);
        Env.Geysers.Remove(id);
        ReleaseLease(vd.Config.Mac);
        return vd;
    }

    /// <summary>Retires a removed device's discovery (bounded) and stops it. Never call under the world lock.</summary>
    public async Task TeardownAsync(VirtualDevice vd)
    {
        // Stops its life cycle first (so it can't re-announce), then clears discovery, state and availability, then disposes.
        await vd.RetireAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        // Its life-cycle thread may have taken a lease again before it stopped.
        if (!_devices.Values.Any(d => d.Config.Mac == vd.Config.Mac)) ReleaseLease(vd.Config.Mac);
    }

    public async Task<bool> RemoveDeviceAsync(string id)
    {
        var vd = await WithLock(() => RemoveDevice(id)).ConfigureAwait(false);
        if (vd is null) return false;
        await TeardownAsync(vd).ConfigureAwait(false);
        return true;
    }

    /// <summary>Back to the default house: devices removed (and their leases released), rooms, network and people reset.</summary>
    public async Task ResetAsync()
    {
        var removed = await WithLock(() =>
        {
            var gone = _devices.Keys.ToList().Select(RemoveDevice).OfType<VirtualDevice>().ToList();
            lock (_leaseLock) Config.Leases.Clear();
            var fresh = DefaultWorld.Create();
            Config.Rooms.Clear();
            Config.Rooms.AddRange(fresh.Rooms);
            Config.Network.Ssid = fresh.Network.Ssid;
            Config.Network.Password = fresh.Network.Password;
            Config.Network.RouterOn = true;
            Config.Network.BrokerReachable = true;
            Config.Network.Flaky = false;
            Config.Network.InterferenceDb = 0;
            Config.People = fresh.People;
            Config.Speed = fresh.Speed;
            Config.Paused = false;
            return (gone, fresh);
        }).ConfigureAwait(false);
        await Task.WhenAll(removed.gone.Select(TeardownAsync)).ConfigureAwait(false);
        // Add the fresh devices only after the old ones are gone from the broker (same MACs, same client ids).
        await WithLock(() => { foreach (var d in removed.fresh.Devices) AddExisting(d); return true; }).ConfigureAwait(false);
    }

    public string? AddRoom(RoomConfig room)
    {
        if (string.IsNullOrWhiteSpace(room.Name) || room.Name.Length > 64) return "Give the room a name (up to 64 characters).";
        room.Name = room.Name.Trim();
        room.Id = "room-" + Guid.NewGuid().ToString("N")[..6];
        ClampRoom(room);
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

    private Task? _stopping;
    private readonly object _stopLock = new();

    /// <summary>Stops once; the host's StopAsync and DisposeAsync may both call it.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_stopLock) return _stopping ??= StopOnceAsync();
    }

    private async Task StopOnceAsync()
    {
        _cts?.Cancel();
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch { } }
        try { await SaveIfDirtyAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _log.LogError(ex, "Could not save {File} on shutdown", _file); }
        await Task.WhenAll(_devices.Values.Select(d => d.DisposeAsync().AsTask())).ConfigureAwait(false);
        _devices.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _cts?.Dispose();
    }
}
