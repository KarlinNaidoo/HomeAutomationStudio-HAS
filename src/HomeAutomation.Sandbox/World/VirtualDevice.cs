using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using HomeAutomation.Simulator;

namespace HomeAutomation.Sandbox.World;

public enum Stage { Off, Booting, Provisioning, WifiScanning, WifiConnecting, WifiFailed, Dhcp, Mdns, MqttConnecting, MqttFailed, Online }

/// <summary>Everything derived from a device's design, computed once per configuration.</summary>
public sealed record DesignCache(int Revision, CircuitPlan Plan, IReadOnlyList<DesignIssue> Issues, PowerBudget Power, IReadOnlyList<DesignedEntity> Entities);

/// <summary>What the hub made of this device (filled by <see cref="HubProbe"/>).</summary>
public sealed record HubView(bool Discovered, bool Online, int Capabilities, int StoredPoints, string? StoredCapability, DateTimeOffset? LastSeen, Dictionary<string, object?>? State);

/// <summary>
/// One device in the sandbox: board + parts + firmware, running its full life cycle (power, boot, Improv,
/// Wi-Fi, DHCP, mDNS, MQTT) and turning the simulated environment into sensor readings with each part's
/// datasheet behaviour.
/// </summary>
public sealed class VirtualDevice : IAsyncDisposable
{
    private readonly SandboxWorld _world;
    private readonly Random _rng;
    private readonly object _logLock = new();
    // Guards state the life-cycle thread changes while the world tick or a snapshot reads it.
    private readonly object _stateLock = new();
    private readonly LinkedList<string> _serial = new();
    private readonly Dictionary<string, SensorChannel> _channels = new();
    private readonly HashSet<Stage> _reached = [];
    private readonly CancellationTokenSource _cts = new();
    // MQTT work the tick and the API queue for this device; sent by a pump outside the world lock.
    private readonly Channel<OutboxItem> _outbox = Channel.CreateUnbounded<OutboxItem>(new UnboundedChannelOptions { SingleReader = true });
    private int _queued;
    private Task? _runner;
    private Task? _pump;
    private volatile bool _rebootRequested;
    private volatile bool _mqttLost;
    // Set while a re-flash clears the old discovery and shuts the old firmware down; cleared by the reboot it ends in.
    private volatile bool _handingOver;
    private volatile string? _brownoutReason;
    private DateTimeOffset _lastTele = DateTimeOffset.MinValue;
    private volatile DesignCache? _design;
    private int _designRevision;
    private long _readingsAtTicks;

    /// <summary>Default time budget for one piece of queued MQTT work; the work gets a token that is cancelled after it.</summary>
    public static readonly TimeSpan WorkBudget = TimeSpan.FromSeconds(10);

    private sealed record OutboxItem(Func<CancellationToken, Task> Work, TimeSpan Budget);

    public VirtualDevice(DeviceConfig config, SandboxWorld world)
    {
        Config = config;
        _world = world;
        _rng = new Random(config.Mac.GetHashCode(StringComparison.Ordinal));
    }

    public DeviceConfig Config { get; }
    public BoardSpec Board => Catalog.Board(Config.Board) ?? Catalog.Boards[0];
    public SimulatedDevice? Firmware { get; private set; }
    public Stage Stage { get; private set; } = Stage.Off;
    public string? StageDetail { get; private set; }
    public string? Ip { get; private set; }
    public int Rssi { get; set; } = -60;
    public DateTimeOffset? BootedAt { get; private set; }
    public DateTimeOffset? OnlineSince { get; private set; }
    public int Boots { get; private set; }
    public int Brownouts { get; private set; }
    public double CurrentMa { get; private set; }
    /// <summary>Live rail loads and LED-strip end voltages (ESP/Pi builds only).</summary>
    public CircuitLive? Circuit { get; private set; }
    public HubView? Hub { get; set; }
    /// <summary>Contact states by part id. Changed and read under the world lock.</summary>
    public Dictionary<string, bool> Contacts { get; } = new();
    /// <summary>Last value each entity reported, by entity key (for the sandbox UI). Changed and read under the world lock.</summary>
    public Dictionary<string, object?> Readings { get; } = new();

    /// <summary>True while the device isn't online: <see cref="Readings"/> then holds the last values seen, not live ones.</summary>
    public bool ReadingsStale => Stage != Stage.Online;

    /// <summary>When <see cref="Readings"/> was last updated (real time), or null before the first reading.</summary>
    public DateTimeOffset? ReadingsAt
    {
        get { var t = Interlocked.Read(ref _readingsAtTicks); return t == 0 ? null : new DateTimeOffset(t, TimeSpan.Zero); }
    }

    /// <summary>Marks the design (board, parts, name, supply...) as changed so <see cref="Design"/> is recomputed.</summary>
    public void DesignChanged() => Interlocked.Increment(ref _designRevision);

    /// <summary>Life-cycle stages reached since the last boot (a copy).</summary>
    public IReadOnlyList<Stage> ReachedStages()
    {
        lock (_stateLock) return _reached.ToList();
    }

    /// <summary>Plan, validation, power budget and entities for the current configuration (cached until it changes).</summary>
    public DesignCache Design
    {
        get
        {
            var c = Config;
            var key = Volatile.Read(ref _designRevision);
            var cached = _design;
            if (cached is not null && cached.Revision == key) return cached;
            var plan = World.Circuit.Plan(c);
            var fresh = new DesignCache(key, plan, DeviceDesign.Validate(c, plan), DeviceDesign.Power(c, plan), DeviceDesign.Entities(c));
            _design = fresh;
            return fresh;
        }
    }

    /// <summary>The MQTT object id of a part's (first) entity.</summary>
    private string ObjId(PartConfig p) => Design.Entities.FirstOrDefault(e => e.Part.Id == p.Id)?.ObjectId ?? p.Id;

    /// <summary>Queues MQTT work for this device. Droppable work (sensor values) is skipped when the broker can't keep up.</summary>
    public void Enqueue(Func<Task> work, bool droppable = false) => Enqueue(_ => work(), droppable);

    /// <summary>
    /// Queues MQTT work that honours a cancellation token. The pump waits for each piece of work to finish (it is never
    /// abandoned while still running); the token is cancelled once <paramref name="budget"/> (default <see cref="WorkBudget"/>)
    /// has passed or the device stops.
    /// </summary>
    public void Enqueue(Func<CancellationToken, Task> work, bool droppable = false, TimeSpan? budget = null)
    {
        if (droppable && Volatile.Read(ref _queued) > 256) return;
        Interlocked.Increment(ref _queued);
        if (!_outbox.Writer.TryWrite(new OutboxItem(work, budget ?? WorkBudget))) Interlocked.Decrement(ref _queued);
    }

    /// <summary>Work items waiting to be sent (for tests and diagnostics).</summary>
    public int QueuedWork => Volatile.Read(ref _queued);

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _outbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Decrement(ref _queued);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(item.Budget);
                try { await item.Work(budget.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { /* broker gone, slow or over budget: the firmware's own reconnect logic deals with it */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    public string NodeName => DeviceDesign.NodeName(Config);
    public string MacColon => string.Join(":", Enumerable.Range(0, 6).Select(i => Config.Mac.Substring(i * 2, 2)));
    public string Hostname => Config.Firmware == "tasmota" ? $"{NodeName}-{Config.Mac[^4..]}" : NodeName;

    /// <summary>The id the hub gives this device once discovered.</summary>
    public string HubId => Config.Firmware == "tasmota" ? $"tasmota:{Config.Mac.ToUpperInvariant()}" : $"mqtt:{Config.Mac.ToLowerInvariant()}";

    public IReadOnlyList<string> SerialTail(int max = 400)
    {
        lock (_logLock) return _serial.Skip(Math.Max(0, _serial.Count - max)).ToList();
    }

    public void Print(string line)
    {
        lock (_logLock)
        {
            _serial.AddLast(line);
            while (_serial.Count > 1500) _serial.RemoveFirst();
        }
        _world.OnSerial(Config.Id, line);
    }

    public void Start()
    {
        _pump = Task.Run(() => PumpAsync(_cts.Token));
        _runner = Task.Run(() => RunAsync(_cts.Token));
    }

    public void Reboot() => _rebootRequested = true;

    // ---------------------------------------------------------------- life cycle

    private bool Interrupted => !Config.Powered || _rebootRequested || _brownoutReason is not null;

    private async Task<bool> WaitAsync(double seconds, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(seconds);
        while (DateTimeOffset.UtcNow < until)
        {
            if (Interrupted || ct.IsCancellationRequested) return false;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        return !Interrupted;
    }

    private void SetStage(Stage s, string? detail = null)
    {
        Stage = s;
        StageDetail = detail;
        lock (_stateLock) _reached.Add(s);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!Config.Powered)
                {
                    await ShutdownAsync(powerCut: true).ConfigureAwait(false);
                    SetStage(Stage.Off, "No power");
                    lock (_stateLock) _reached.Clear();
                    while (!Config.Powered && !ct.IsCancellationRequested) await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }
                var reason = _brownoutReason is not null ? "BROWNOUT_RST" : _rebootRequested ? "SW_CPU_RESET" : "POWERON_RESET";
                _rebootRequested = false;
                _handingOver = false;
                _brownoutReason = null;
                await ShutdownAsync(powerCut: true).ConfigureAwait(false);
                lock (_stateLock) _reached.Clear();
                await LifeAsync(reason, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task LifeAsync(string resetReason, CancellationToken ct)
    {
        SetStage(Stage.Booting, resetReason);
        Boots++;
        BootedAt = DateTimeOffset.UtcNow;
        OnlineSince = null;
        Ip = null;
        lock (_stateLock) _channels.Clear();
        if (resetReason == "BROWNOUT_RST") { Print(""); Print("Brownout detector was triggered"); Print(""); }
        foreach (var line in BootLog(resetReason))
        {
            Print(line);
            if (!await WaitAsync(0.06, ct)) return;
        }
        await CreateFirmwareAsync().ConfigureAwait(false);
        foreach (var line in SetupLog()) { Print(line); if (!await WaitAsync(0.05, ct)) return; }

        // Improv / onboarding: a board fresh out of the box has no Wi-Fi credentials.
        if (!Config.Provisioned || string.IsNullOrEmpty(Config.WifiSsid))
        {
            SetStage(Stage.Provisioning, OnboardingHint());
            foreach (var line in ProvisioningLog()) Print(line);
            while (!Config.Provisioned || string.IsNullOrEmpty(Config.WifiSsid))
                if (!await WaitAsync(0.2, ct)) return;
            foreach (var line in ProvisionedLog()) Print(line);
        }

    wifi:
        var attempt = 0;
        while (true)
        {
            if (Interrupted) return;
            attempt++;
            SetStage(Stage.WifiScanning, $"Attempt {attempt}");
            ScanLog();
            if (!await WaitAsync(Config.Firmware == "pi-agent" ? 0.6 : 1.2, ct)) return;
            var net = _world.Config.Network;
            var visible = net.RouterOn && Rssi > -92;
            if (!visible || Config.WifiSsid != net.Ssid)
            {
                Fail(visible ? $"Network '{Config.WifiSsid}' not found" : "No access point found");
                if (attempt == 3 && Config.Firmware == "esphome") Log('W', "wifi", $"Starting fallback AP '{Config.Name} Fallback Hotspot'");
                if (!await WaitAsync(Math.Min(2 * attempt, 8), ct)) return;
                continue;
            }
            SetStage(Stage.WifiConnecting, net.Ssid);
            ConnectingLog(net.Ssid);
            if (!await WaitAsync(0.9, ct)) return;
            if (Config.WifiPassword != net.Password)
            {
                Fail("Authentication failed: wrong password", authFail: true);
                if (!await WaitAsync(Math.Min(2 * attempt, 8), ct)) return;
                continue;
            }
            if (Rssi < -84 && _rng.NextDouble() < (Rssi + 84) / -8.0)
            {
                Fail($"Association timed out (signal {Rssi} dBm too weak)");
                if (!await WaitAsync(2, ct)) return;
                continue;
            }
            break;
        }

        SetStage(Stage.Dhcp);
        if (!await WaitAsync(0.4, ct)) return;
        var lease = _world.Lease(Config.Mac);
        while (lease is null)
        {
            SetStage(Stage.Dhcp, "No free address in the DHCP pool");
            if (!await WaitAsync(5, ct)) return;
            lease = _world.Lease(Config.Mac);
        }
        Ip = lease;
        if (Firmware is not null) Firmware.Ip = Ip;
        ConnectedLog();

        SetStage(Stage.Mdns);
        if (!await WaitAsync(0.2, ct)) return;
        MdnsLog();

        while (true)
        {
            if (Interrupted) return;
            if (_handingOver) { if (!await WaitAsync(0.1, ct)) return; continue; }
            if (!WifiUp()) { WifiLostLog(); goto wifi; }
            SetStage(Stage.MqttConnecting, $"{_world.Options.MqttHost}:{_world.Options.MqttPort}");
            MqttLog("connecting");
            if (!_world.Config.Network.BrokerReachable)
            {
                if (!await WaitAsync(1.5, ct)) return;
                SetStage(Stage.MqttFailed, "Broker unreachable (blocked on the virtual LAN)");
                MqttLog("failed", "TCP connect timed out");
                if (!await WaitAsync(3, ct)) return;
                continue;
            }
            try
            {
                _mqttLost = false;
                if (Firmware is null) await CreateFirmwareAsync().ConfigureAwait(false);
                Firmware!.Ip = Ip;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                await Firmware.ConnectAsync(_world.Options.MqttHost, _world.Options.MqttPort, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SetStage(Stage.MqttFailed, ex.Message);
                MqttLog("failed", ex.Message);
                if (!await WaitAsync(3, ct)) return;
                continue;
            }
            SetStage(Stage.Online);
            OnlineSince = DateTimeOffset.UtcNow;
            MqttLog("connected");
            _lastTele = DateTimeOffset.MinValue;
            ClearLegacyDiscovery();

            while (true)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                if (Interrupted) return;
                if (!WifiUp())
                {
                    await DropConnectionAsync().ConfigureAwait(false);
                    WifiLostLog();
                    goto wifi;
                }
                // A re-flash is shutting the old firmware down on purpose: wait for its reboot, never reconnect the old one.
                if (_handingOver) continue;
                if (!_world.Config.Network.BrokerReachable || _mqttLost || Firmware?.IsConnected != true)
                {
                    await DropConnectionAsync().ConfigureAwait(false);
                    MqttLog("lost", _mqttLost ? "TCP disconnected" : "Broker unreachable");
                    break;
                }
            }
        }
    }

    private bool WifiUp()
    {
        var net = _world.Config.Network;
        if (!net.RouterOn || Config.WifiSsid != net.Ssid || Config.WifiPassword != net.Password) return false;
        if (Rssi <= -92) return false;
        if (net.Flaky && _rng.NextDouble() < 0.0025) return false; // ~ one drop every 40 s
        return true;
    }

    /// <summary>The network path to the broker is gone; the board keeps running (and keeps its relay states).</summary>
    private async Task DropConnectionAsync()
    {
        _world.MdnsRemove(Config.Id);
        if (Firmware is { } fw)
        {
            try { await fw.PowerCutAsync().ConfigureAwait(false); } catch { }
        }
    }

    private async Task ShutdownAsync(bool powerCut)
    {
        var fw = Firmware;
        if (fw is null) return;
        Firmware = null;
        _world.MdnsRemove(Config.Id);
        try
        {
            if (powerCut) await fw.PowerCutAsync().ConfigureAwait(false);
            await fw.DisposeAsync().ConfigureAwait(false);
        }
        catch { /* already gone */ }
    }

    /// <summary>
    /// Earlier sandboxes named entities by part id; ESPHome names them by entity name. Remove the old retained discovery
    /// topics once connected so the hub doesn't keep ghost entities.
    /// </summary>
    private void ClearLegacyDiscovery()
    {
        if (Config.Firmware == "tasmota" || Firmware is not { } fw) return;
        var current = Design.Entities.Select(e => (DeviceDesign.Domain(e.Entity.Kind), e.ObjectId)).ToHashSet();
        var legacy = Design.Entities.Where(e => e.Key != e.ObjectId && !current.Contains((DeviceDesign.Domain(e.Entity.Kind), e.Key)))
            .Select(e => $"homeassistant/{DeviceDesign.Domain(e.Entity.Kind)}/{NodeName}/{e.Key}/config").ToList();
        if (legacy.Count > 0) Enqueue(() => fw.ClearRetainedAsync(legacy));
    }

    private async Task CreateFirmwareAsync()
    {
        if (Firmware is { } old)
        {
            Firmware = null;
            try { await old.DisposeAsync().ConfigureAwait(false); } catch { /* already gone */ }
        }
        var fw = BuildFirmware();
        fw.Serial += Print;
        fw.Traffic += t => _world.OnTraffic(Config.Id, t);
        fw.ConnectionLost += () => _mqttLost = true;
        Firmware = fw;
    }

    /// <summary>The firmware for the current configuration, not connected and with no events wired.</summary>
    private SimulatedDevice BuildFirmware()
    {
        SimulatedDevice fw;
        if (Config.Firmware == "tasmota")
        {
            var model = Config.Board switch
            {
                "sonoff-pow" => SonoffModel.PowR2,
                "sonoff-dual" => SonoffModel.Dual,
                "sonoff-b05" => SonoffModel.RgbBulb,
                _ => SonoffModel.BasicR2,
            };
            var s = new TasmotaSonoff(NodeName, Config.Mac, model, Config.Name) { ExternalEnergyAccounting = true, TimeSource = () => _world.SimClock };
            s.AddEnergyKwh(Config.EnergyKwh - s.EnergyTotalKwh);
            s.PowerChanged += (_, _) => _world.Nudge();
            fw = s;
        }
        else
        {
            var comps = Design.Entities.Select(e => new EsphomeComponent
            {
                Type = e.Entity.Kind switch
                {
                    EntityKind.Light => EsphomeComponentType.Light,
                    EntityKind.Switch => EsphomeComponentType.Switch,
                    EntityKind.Binary => EsphomeComponentType.BinarySensor,
                    _ => EsphomeComponentType.Sensor,
                },
                ObjectId = e.ObjectId,
                Name = e.Name,
                Platform = e.Spec.EsphomePlatform ?? "template",
                DeviceClass = e.Entity.DeviceClass,
                Unit = e.Entity.Unit,
                AccuracyDecimals = e.Entity.Decimals,
                LightMode = EsphomeLightMode.Rgb,
                Effects = e.Entity.Kind == EntityKind.Light ? ["None", "Rainbow", "Color Wipe", "Twinkle"] : null,
            }).ToList();
            var pi = Config.Firmware == "pi-agent";
            var node = new EsphomeNode(NodeName, Config.Name, Config.Mac, Board.PlatformBoard, comps,
                pi ? "Raspberry Pi Ltd" : "espressif", pi ? "has-pi-agent 0.1.0" : $"esphome v{EsphomeNode.EsphomeVersion}");
            if (pi) node.LogFormat = (level, tag, msg) => $"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} has-agent[412]: {(level switch { 'E' => "ERROR", 'W' => "WARNING", 'D' => "DEBUG", _ => "INFO" })} {tag}: {msg}";
            node.OutputChanged += _ => _world.Nudge();
            node.SuggestedArea = _world.Config.Rooms.FirstOrDefault(r => r.Id == Config.RoomId)?.Name;
            fw = node;
        }
        return fw;
    }

    // ---------------------------------------------------------------- physics and sensors

    /// <summary>Lux, heat, pumps and geysers this device's outputs put into the world. Called every tick.</summary>
    public void ApplyEffects(HouseEnvironment env)
    {
        CurrentMa = 0;
        if (!Config.Powered || Stage == Stage.Off) return;
        var room = env.Room(Config.RoomId);
        var design = Design;
        double ma = design.Power.IdleMa;

        if (Firmware is TasmotaSonoff s)
        {
            for (var i = 1; i <= s.RelayCount; i++)
            {
                if (!s.Power(i)) continue;
                var part = Config.Parts.ElementAtOrDefault(i - 1);
                ApplyLoad(env, room, part, s.Model == SonoffModel.RgbBulb ? 300 * s.Dimmer / 100.0 : null);
            }
            if (Geyser(env) is { } g) g.RelayOn = s.Power(1);
        }
        else if (Firmware is EsphomeNode node)
        {
            var stripLevels = new Dictionary<string, double>();
            var relays = new Dictionary<string, bool>();
            foreach (var p in Config.Parts)
            {
                var spec = Catalog.Part(p.Part);
                if (spec?.Interface == PartInterface.LedStrip && node.Light(ObjId(p)) is { On: true } l)
                {
                    var leds = World.Circuit.StripLeds(p, spec);
                    var colour = (l.Color.R + l.Color.G + l.Color.B) / (3 * 255.0);
                    var level = l.Brightness / 255.0 * (l.Effect is "None" or "" ? colour : 0.4);
                    ma += leds * World.Circuit.StripSpec(spec.Id).PixelA * 1000 * level;
                    stripLevels[p.Id] = level;
                    room.ArtificialLux += 2.5 * leds * level;
                }
                else if (spec?.Interface == PartInterface.Relay && node.Switch(ObjId(p)) == true)
                {
                    relays[p.Id] = true;
                    ma += spec.ActiveMa;
                    ApplyLoad(env, room, p, null);
                }
            }
            if (Geyser(env) is { } g)
                g.RelayOn = Config.Parts.Any(p => p.Drives == "geyser" && node.Switch(ObjId(p)) == true);
            Circuit = World.Circuit.Live(Config, design.Plan, stripLevels, relays);
        }
        CurrentMa = ma;
        if (Stage != Stage.Booting && _brownoutReason is null && Config.Firmware != "tasmota" && Circuit?.Overload is { } overload)
        {
            Brownouts++;
            _brownoutReason = $"Supply overloaded: {overload}";
        }
    }

    private static void ApplyLoad(HouseEnvironment env, RoomState room, PartConfig? part, double? lux)
    {
        switch (part?.Drives)
        {
            case "light": room.ArtificialLux += lux ?? DeviceDesign.Option(part, Catalog.Part(part.Part), "lampLux", 250); break;
            case "heater": room.HeatWatts += DeviceDesign.Option(part, Catalog.Part(part.Part), "loadWatts", 2000); break;
            case "pump": room.PumpOn = true; break;
            case null: if (lux is not null) room.ArtificialLux += lux.Value; break;
        }
    }

    public GeyserState? Geyser(HouseEnvironment env)
        => Config.Parts.Any(p => p.Drives == "geyser") ? env.Geysers.GetValueOrDefault(Config.Id) : null;

    private double LoadWatts(HouseEnvironment env)
    {
        if (Geyser(env) is { } g) return g.Heating ? g.ElementWatts : 0;
        double w = 0;
        foreach (var p in Config.Parts)
        {
            var spec = Catalog.Part(p.Part);
            if (spec?.Interface != PartInterface.Relay) continue;
            var on = Firmware switch
            {
                EsphomeNode n => n.Switch(ObjId(p)) == true,
                TasmotaSonoff s => s.Power(Math.Max(1, Config.Parts.IndexOf(p) + 1)),
                _ => false,
            };
            if (on) w += DeviceDesign.Option(p, spec, "loadWatts", 60);
        }
        return w;
    }

    /// <summary>
    /// Samples every sensor with its datasheet behaviour and queues what the firmware would publish. Called every tick
    /// under the world lock; it does no network I/O itself.
    /// </summary>
    public void Tick(HouseEnvironment env, double realSeconds, double simSeconds, DateTimeOffset now)
    {
        // Energy is counted whenever the board is powered and running (relays keep their state while it is offline).
        if (Config.Powered && Firmware is not null && Stage != Stage.Off)
            Config.EnergyKwh += LoadWatts(env) / 1000 * simSeconds / 3600;
        if (Stage != Stage.Online || Firmware is null) return;
        Interlocked.Exchange(ref _readingsAtTicks, now.UtcTicks);
        var room = env.Room(Config.RoomId);
        var load = LoadWatts(env);

        if (Firmware is TasmotaSonoff s)
        {
            s.WifiSignal = Rssi;
            if (s.Model == SonoffModel.PowR2)
            {
                s.AddEnergyKwh(Config.EnergyKwh - s.EnergyTotalKwh);
                var measured = Geyser(env) is { } g ? (g.Heating ? g.ElementWatts : 0) : (Config.Parts.FirstOrDefault() is { } rp ? DeviceDesign.Option(rp, Catalog.Part("relay"), "loadWatts", 60) : 60);
                measured = Math.Round(measured * (1 + (_rng.NextDouble() - 0.5) * 0.01), 1);
                var changed = Math.Abs(s.LoadWatts - measured) > Math.Max(5, measured * 0.02);
                s.LoadWatts = measured;
                if (changed) Enqueue(s.ReportEnergyAsync, droppable: true);
                Readings["power"] = s.PowerWatts;
                Readings["energy"] = Math.Round(s.EnergyTotalKwh, 3);
            }
            for (var i = 1; i <= s.RelayCount; i++) Readings[$"relay{i}"] = s.Power(i);
            if ((now - _lastTele).TotalSeconds >= _world.Options.TelePeriodSeconds)
            {
                _lastTele = now;
                Enqueue(s.SendTelemetryAsync, droppable: true);
            }
            return;
        }

        if (Firmware is not EsphomeNode node) return;
        var interval = _world.Options.SensorIntervalSeconds;
        foreach (var e in Design.Entities)
        {
            // Between a re-design and the reboot into it the running firmware doesn't have the new entities yet.
            if (!node.Has(e.ObjectId)) continue;
            switch (e.Entity.Kind)
            {
                case EntityKind.Light:
                    if (node.Light(e.ObjectId) is { } l)
                        Readings[e.Key] = new { on = l.On, brightness = l.Brightness, color = $"#{l.Color.R:x2}{l.Color.G:x2}{l.Color.B:x2}", effect = l.Effect };
                    continue;
                case EntityKind.Switch:
                    Readings[e.Key] = node.Switch(e.ObjectId);
                    continue;
                case EntityKind.Binary:
                    var b = BinaryTruth(e, room, now);
                    var changedB = !Equals(Readings.GetValueOrDefault(e.Key), b);
                    Readings[e.Key] = b;
                    var objB = e.ObjectId;
                    // The node only publishes on change; skip queueing when nothing changed.
                    if (changedB || node.Binary(objB) != b) Enqueue(() => node.SetBinaryAsync(objB, b));
                    continue;
            }

            if (e.Entity.Quantity is not { } q) continue;
            var truth = Truth(q, e, env, room, load, now);
            SensorChannel? ch;
            lock (_stateLock)
            {
                if (!_channels.TryGetValue(e.Key, out ch))
                {
                    var bias = (_rng.NextDouble() - 0.5) * e.Entity.Accuracy; // each physical part is a little off
                    _channels[e.Key] = ch = new SensorChannel { Lagged = truth, Bias = bias, NextAt = now.AddSeconds(_rng.NextDouble() * 2) };
                }
            }
            ch.Lagged = e.Entity.LagSeconds > 0
                ? ch.Lagged + (truth - ch.Lagged) * (1 - Math.Exp(-realSeconds * Math.Max(1, _world.Config.Speed / 30) / e.Entity.LagSeconds))
                : truth;
            if (now < ch.NextAt) continue;
            var every = Math.Max(DeviceDesign.Option(e.Part, e.Spec, "interval", interval), e.Spec.MinIntervalSeconds);
            if (q is Quantity.WifiSignal) every = Math.Max(every, 10);
            ch.NextAt = now.AddSeconds(every);

            if (e.Spec.ReadFailureRate > 0 && _rng.NextDouble() < e.Spec.ReadFailureRate)
            {
                Log('W', e.Spec.EsphomePlatform ?? "sensor", e.Spec.Id == "dht22" ? "Requesting data from DHT failed!" : $"'{e.Name}': read failed");
                continue;
            }
            var value = Measure(e.Entity, ch, truth);
            Readings[e.Key] = value;
            var obj = e.ObjectId;
            Enqueue(() => node.SetSensorAsync(obj, value), droppable: true);
        }
    }

    private bool BinaryTruth(DesignedEntity e, RoomState room, DateTimeOffset now)
    {
        switch (e.Entity.Quantity)
        {
            case Quantity.Motion:
                if (BootedAt is { } boot && (now - boot).TotalSeconds < e.Spec.WarmupSeconds)
                    return _rng.NextDouble() < 0.04; // PIR still settling: random false triggers
                var hold = DeviceDesign.Option(e.Part, e.Spec, "holdSeconds", 3);
                return (now - room.LastMotion).TotalSeconds < hold;
            case Quantity.Presence:
                return room.Occupants > 0;
            case Quantity.Contact:
                return Contacts.GetValueOrDefault(e.Part.Id);
            default:
                return false;
        }
    }

    private double Truth(Quantity q, DesignedEntity e, HouseEnvironment env, RoomState room, double load, DateTimeOffset now) => q switch
    {
        Quantity.Temperature when DeviceDesign.Option(e.Part, e.Spec, "water") > 0 => WaterTemp(env) ?? room.Temperature,
        Quantity.Temperature => room.Temperature + SelfHeating(e),
        Quantity.Humidity => room.Humidity,
        Quantity.Pressure => env.Pressure,
        Quantity.Illuminance => room.Lux,
        Quantity.Moisture => room.Soil,
        Quantity.WifiSignal => Rssi,
        Quantity.Uptime => BootedAt is { } b ? (now - b).TotalSeconds : 0,
        Quantity.Power => load,
        Quantity.Voltage => env.MainsVoltage,
        Quantity.Current => load / env.MainsVoltage,
        Quantity.Energy => Config.EnergyKwh,
        _ => 0,
    };

    private double? WaterTemp(HouseEnvironment env)
        => env.Geysers.FirstOrDefault(g => _world.DeviceRoom(g.Key) == Config.RoomId).Value?.WaterTemp;

    /// <summary>A BME280 on the same board as a busy ESP reads warm.</summary>
    private static double SelfHeating(DesignedEntity e) => e.Spec.Id == "bme280" ? 0.9 : 0;

    private double Measure(EntitySpec spec, SensorChannel ch, double truth)
    {
        if (spec.Quantity is Quantity.Uptime or Quantity.Energy or Quantity.WifiSignal) return Math.Round(truth, spec.Decimals);
        var lagged = ch.Lagged;
        var acc = spec.RelativeAccuracy ? Math.Abs(lagged) * spec.Accuracy / 100 : spec.Accuracy;
        var bias = spec.RelativeAccuracy ? lagged * ch.Bias / 100 : ch.Bias;
        var v = lagged + bias + Gaussian() * acc * 0.25;
        if (spec.Resolution > 0) v = Math.Round(v / spec.Resolution) * spec.Resolution;
        return Math.Round(Math.Clamp(v, spec.Min, spec.Max), Math.Max(spec.Decimals, 2));
    }

    private double Gaussian()
    {
        var u1 = 1.0 - _rng.NextDouble();
        var u2 = _rng.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    // ---------------------------------------------------------------- actions

    /// <summary>
    /// Re-flash (or factory reset): removes the old firmware's retained discovery, then reboots into the new one; in order,
    /// off the world lock. A re-flash clears only the topics the new firmware won't publish again (old minus new), so the
    /// hub updates the device instead of removing and re-adding it; a factory reset (<paramref name="all"/>) clears them all.
    /// While this runs the life thread is told it is handing over, so the clean disconnect isn't taken for a lost broker
    /// (which would reconnect the OLD firmware and re-announce what was just cleared).
    /// </summary>
    public void ClearDiscoveryThenReboot(bool all = false)
    {
        _handingOver = true;
        // One work item: the reboot can't start while the old discovery is still being cleared, and always follows it.
        Enqueue(async ct =>
        {
            try
            {
                var old = Firmware;
                if (old is null) return;
                HashSet<string> keep = all ? [] : NewDiscoveryTopics();
                var stale = old.DiscoveryTopics.Where(t => !keep.Contains(t)).ToList();
                if (old.IsConnected)
                {
                    try
                    {
                        await old.ClearRetainedAsync(stale, ct).ConfigureAwait(false);
                        // Like ESPHome's shutdown before a reflash: publish 'offline' and disconnect cleanly.
                        await old.ShutdownCleanlyAsync(ct).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { await old.PowerCutAsync().ConfigureAwait(false); }
                }
                // Offline (or the session dropped part-way): clear from a short-lived client of our own if the broker is reachable.
                if (stale.Count > 0 && _world.Config.Network.BrokerReachable)
                    await SimulatedDevice.ClearRetainedWithTemporaryClientAsync(_world.Options.MqttHost, _world.Options.MqttPort,
                        old.ClientId + "-reflash", stale, ct).ConfigureAwait(false);
            }
            finally
            {
                Reboot();
            }
        }, budget: WorkBudget);
    }

    /// <summary>Discovery topics the firmware for the current configuration will publish.</summary>
    private HashSet<string> NewDiscoveryTopics()
    {
        try
        {
            var fresh = BuildFirmware();
            var topics = fresh.DiscoveryTopics.ToHashSet(StringComparer.Ordinal);
            _ = fresh.DisposeAsync().AsTask();
            return topics;
        }
        catch (Exception) { return []; }
    }

    public Task<string?> ActAsync(string action, Dictionary<string, string>? args, HouseEnvironment env) => Task.FromResult(Act(action, args, env));

    public string? Act(string action, Dictionary<string, string>? args, HouseEnvironment env)
    {
        switch (action)
        {
            case "power-on": Config.Powered = true; return null;
            case "power-off": Config.Powered = false; return null;
            case "reboot": Reboot(); return null;
            case "button":
                if (Firmware is EsphomeNode n) Enqueue(n.PressButtonAsync);
                else if (Firmware is TasmotaSonoff s)
                {
                    var index = int.TryParse(args?.GetValueOrDefault("index"), out var i) ? i : 1;
                    if (index < 1 || index > s.RelayCount) return $"This device has relays 1 to {s.RelayCount}.";
                    Enqueue(() => s.PressButtonAsync(index));
                }
                else return "The device is not running.";
                return null;
            case "contact":
                var contacts = Config.Parts.Where(p => Catalog.Part(p.Part)?.Entities.Any(e => e.Quantity == Quantity.Contact) == true).Select(p => p.Id).ToList();
                var part = args?.GetValueOrDefault("part") ?? contacts.FirstOrDefault();
                if (part is null) return "This device has no contact sensor.";
                if (!contacts.Contains(part)) return $"'{part}' is not a contact sensor on this device.";
                Contacts[part] = !Contacts.GetValueOrDefault(part);
                return null;
            case "shower":
                if (Geyser(env) is not { } g) return "This device doesn't heat a geyser.";
                env.Shower(g, _world.Config.Rooms);
                return null;
            case "provision":
                var ssid = args?.GetValueOrDefault("ssid");
                var password = args?.GetValueOrDefault("password");
                if (string.IsNullOrEmpty(ssid)) return "Give the Wi-Fi network name.";
                if (SandboxWorld.CheckText(new DeviceDraft { WifiSsid = ssid, WifiPassword = password }) is { } tooLong) return tooLong;
                Config.WifiSsid = ssid;
                Config.WifiPassword = password ?? "";
                Config.Provisioned = true;
                if (Stage != Stage.Provisioning) Reboot();
                return null;
            case "factory-reset":
                Config.Provisioned = false;
                Config.WifiSsid = null;
                Config.WifiPassword = null;
                ClearDiscoveryThenReboot(all: true);
                return null;
            default:
                return $"Unknown action '{action}'.";
        }
    }

    // ---------------------------------------------------------------- serial logs in each firmware's own style

    private string Clock => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private void Log(char level, string tag, string message)
    {
        if (Config.Firmware == "tasmota") Print($"{DateTime.Now:HH:mm:ss.fff} {tag.ToUpperInvariant()[..Math.Min(3, tag.Length)]}: {message}");
        else if (Config.Firmware == "pi-agent") Print($"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} {tag}: {message}");
        else Print($"[{Clock}][{level}][{tag}]: {message}");
    }

    private string OnboardingHint() => Config.Firmware switch
    {
        "tasmota" => $"Join the 'tasmota-{Config.Mac[^6..]}-{Config.Mac[^4..]}' hotspot or use Improv Serial",
        "pi-agent" => "Set Wi-Fi in Raspberry Pi Imager (or wpa_supplicant.conf on the boot partition)",
        _ => Board.HasBle ? "Waiting for Improv over Bluetooth or USB" : "Waiting for Improv over USB serial",
    };

    private IEnumerable<string> BootLog(string reason)
    {
        var b = Board;
        if (Config.Firmware == "pi-agent")
        {
            yield return "[    0.000000] Booting Linux on physical CPU 0x0000000000 [0x410fd034]";
            yield return "[    0.000000] Linux version 6.12.25+rpt-rpi-v8 (Raspberry Pi OS 13, Debian trixie)";
            yield return $"[    0.000000] Machine model: {b.PlatformBoard}";
            yield return "[    1.912310] mmc0: new high speed SDHC card at address aaaa";
            yield return "[    3.104421] systemd[1]: Detected architecture arm64.";
            yield return "[    4.551002] brcmfmac: brcmf_c_preinit_dcmds: Firmware: BCM43430/2 wl0: Oct 24 2024 version 7.45.265";
            yield return $"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} systemd[1]: Started has-agent.service - HAS Pi agent.";
            yield break;
        }
        if (Config.Firmware == "tasmota")
        {
            yield return $"{DateTime.Now:HH:mm:ss}.001 HDW: {b.Chip}";
            yield return $"{DateTime.Now:HH:mm:ss}.051 CFG: Loaded from flash at FB, Count {Boots + 20}";
            yield return $"{DateTime.Now:HH:mm:ss}.059 QPC: Count 1";
            yield return $"{DateTime.Now:HH:mm:ss}.064 Project tasmota - {Config.Name} Version 14.4.1(release-tasmota)-2_7_8";
            yield break;
        }
        var classic = b.Id == "esp32-devkit";
        // The classic ESP32 ROM and the newer (S3/C3/C6) ROMs word the reset reasons differently.
        var rst = classic
            ? reason switch { "BROWNOUT_RST" => "0xf (BROWNOUT_RST)", "SW_CPU_RESET" => "0xc (SW_CPU_RESET)", _ => "0x1 (POWERON_RESET)" }
            : reason switch { "BROWNOUT_RST" => "0xf (BROWNOUT_RST)", "SW_CPU_RESET" => "0xc (RTC_SW_CPU_RST)", _ => "0x1 (POWERON)" };
        if (b.Family == "esp8266")
        {
            yield return $" ets Jan  8 2013,rst cause:{(reason == "POWERON_RESET" ? 1 : 2)}, boot mode:(3,6)";
            yield return "load 0x4010f000, len 3424, room 16";
            yield return $"[{Clock}][I][logger:171]: Log initialized";
        }
        else
        {
            if (classic)
            {
                yield return "ets Jul 29 2019 12:21:46";
                yield return "";
                yield return $"rst:{rst},boot:0x13 (SPI_FAST_FLASH_BOOT)";
                yield return "configsip: 0, SPIWP:0xee";
                yield return "clk_drv:0x00,q_drv:0x00,d_drv:0x00,cs0_drv:0x00,hd_drv:0x00,wp_drv:0x00";
                yield return "mode:DIO, clock div:2";
                yield return "load:0x3fff0030,len:7104";
                yield return "entry 0x400805cc";
            }
            else
            {
                var (rom, build, entry) = b.Id switch
                {
                    "esp32-c6" => ("esp32c6-20220919", "Sep 19 2022", "0x4086c410"),
                    "esp32-c3" => ("esp32c3-api1-20210207", "Feb  7 2021", "0x403ce000"),
                    _ => ("esp32s3-20210327", "Mar 27 2021", "0x403c98ac"),
                };
                yield return "ESP-ROM:" + rom;
                yield return "Build:" + build;
                yield return $"rst:{rst},boot:0x8 (SPI_FAST_FLASH_BOOT)";
                yield return "SPIWP:0xee";
                yield return "mode:DIO, clock div:1";
                yield return $"entry {entry}";
            }
            yield return "I (29) boot: ESP-IDF 5.3.2 2nd stage bootloader";
            yield return $"I (30) boot: chip: {b.Chip}";
            yield return "I (61) boot: Loaded app from partition at offset 0x10000";
            yield return $"[{Clock}][I][logger:171]: Log initialized";
            yield return $"[{Clock}][C][safe_mode:079]: There have been {(reason == "BROWNOUT_RST" ? Brownouts : 0)} suspected unsuccessful boot attempts";
        }
        yield return $"[{Clock}][I][app:029]: Running through setup()...";
    }

    private IEnumerable<string> SetupLog()
    {
        if (Config.Firmware == "tasmota") yield break;
        var b = Board;
        var i2c = Config.Parts.FirstOrDefault(p => Catalog.Part(p.Part)?.Interface == PartInterface.I2c);
        if (i2c is not null && Config.Firmware == "esphome")
        {
            yield return $"[{Clock}][C][i2c.idf:068]: Setting up I2C bus... SDA {i2c.Pins.GetValueOrDefault("sda")} SCL {i2c.Pins.GetValueOrDefault("scl")}";
            foreach (var p in Config.Parts)
                if (Catalog.Part(p.Part)?.I2cAddress is { } a) yield return $"[{Clock}][C][i2c.idf:089]: Found i2c device at address 0x{a:X2}";
        }
        if (Config.Firmware == "esphome")
        {
            var buses = Config.Parts.Where(p => Catalog.Part(p.Part)?.Interface == PartInterface.OneWire).GroupBy(p => p.Pins.GetValueOrDefault("data") ?? "?");
            foreach (var bus in buses)
            {
                yield return $"[{Clock}][C][gpio.one_wire:020]: GPIO 1-wire bus:";
                yield return $"[{Clock}][C][gpio.one_wire:021]:   Pin: {bus.Key}";
                yield return $"[{Clock}][C][gpio.one_wire:080]:   Found devices:";
                foreach (var p in bus)
                    yield return $"[{Clock}][C][gpio.one_wire:082]:     {DeviceDesign.OneWireHex(DeviceDesign.OneWireAddress(Config, p))} (DS18B20)";
            }
        }
        foreach (var issue in Design.Issues.Where(i => i.Level == "error"))
        {
            // Only wiring/config errors are something the firmware itself would complain about; power and safety problems
            // are the sandbox's electrical checks, so they are tagged as such rather than as a config error.
            yield return Config.Firmware == "pi-agent"
                ? $"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} has-agent[412]: {(issue.Category == "safety" ? "CRITICAL safety" : issue.Category == "power" ? "ERROR power" : "ERROR config")}: {issue.Message}"
                : issue.Category is "safety" or "power"
                    ? $"[{Clock}][E][sandbox.{issue.Category}]: {issue.Message}"
                    : $"[{Clock}][E][component:{issue.PartId ?? "config"}]: {issue.Message}";
        }
        foreach (var p in Config.Parts)
        {
            var spec = Catalog.Part(p.Part);
            if (spec is null || spec.Interface == PartInterface.Internal) continue;
            var pins = string.Join(", ", p.Pins.Select(kv => $"{kv.Key}={kv.Value}"));
            if (Config.Firmware == "pi-agent")
                yield return $"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} has-agent[412]: INFO {spec.EsphomePlatform}: '{p.Name}' ready ({pins})";
            else
                yield return $"[{Clock}][C][{spec.EsphomePlatform}:0{40 + spec.Id.Length}]: Setting up '{p.Name}' ({spec.Name}{(pins.Length > 0 ? ", " + pins : "")})";
            if (spec.WarmupSeconds > 0 && Config.Firmware != "pi-agent")
                yield return $"[{Clock}][W][{spec.EsphomePlatform}]: '{p.Name}' PIR needs ~{spec.WarmupSeconds:0} s to settle; expect false triggers";
        }
        if (Config.Firmware == "esphome")
            yield return $"[{Clock}][C][wifi:048]: Setting up WiFi... (MAC {MacColon})";
        _ = b;
    }

    private IEnumerable<string> ProvisioningLog()
    {
        if (Config.Firmware == "tasmota")
        {
            yield return $"{DateTime.Now:HH:mm:ss.fff} WIF: No Wi-Fi credentials, WifiManager active for 3 minutes";
            yield return $"{DateTime.Now:HH:mm:ss.fff} HTP: Web server active on {Hostname} with IP address 192.168.4.1";
            yield break;
        }
        if (Config.Firmware == "pi-agent")
        {
            yield return $"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} wpa_supplicant[480]: wlan0: no network configured";
            yield break;
        }
        yield return $"[{Clock}][W][wifi:136]: No WiFi credentials stored";
        yield return $"[{Clock}][C][improv_serial:032]: Setting up Improv Serial...";
        if (Board.HasBle)
            yield return $"[{Clock}][C][esp32_improv:035]: Setting up Improv BLE service... advertising as '{NodeName}'";
        yield return $"[{Clock}][I][wifi:300]: Starting fallback AP '{Config.Name} Fallback Hotspot' (captive portal at 192.168.4.1)";
    }

    private IEnumerable<string> ProvisionedLog()
    {
        if (Config.Firmware == "esphome")
        {
            yield return $"[{Clock}][D][esp32_improv:208]: Received Improv Wi-Fi settings ssid={Config.WifiSsid}, password=" + new string('*', Config.WifiPassword?.Length ?? 0);
            yield return $"[{Clock}][I][esp32_improv:270]: Provisioning... credentials saved to flash";
        }
        else if (Config.Firmware == "tasmota")
            yield return $"{DateTime.Now:HH:mm:ss.fff} WIF: Credentials for SSId1 '{Config.WifiSsid}' saved, restarting Wi-Fi";
        else
            yield return $"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} NetworkManager[455]: wlan0: profile '{Config.WifiSsid}' added";
    }

    private void ScanLog()
    {
        var net = _world.Config.Network;
        if (Config.Firmware == "tasmota") { Log('I', "WIF", "Checking connection..."); return; }
        if (Config.Firmware == "pi-agent") { Print($"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} wpa_supplicant[480]: wlan0: Trying to associate with SSID '{Config.WifiSsid}'"); return; }
        Log('D', "wifi:503", "Starting scan...");
        Log('D', "wifi:518", "Found networks:");
        if (net.RouterOn && Rssi > -92)
            Log('I', "wifi:561", $"- '{net.Ssid}' (02:1A:11:F0:7C:21) {Bars(Rssi)} Ch: 6 RSSI: {Rssi} dB");
        Log('D', "wifi:564", $"- 'Neighbour_5G' (6C:5A:B0:44:12:9E) {Bars(-83)} Ch: 11 RSSI: -83 dB");
        Log('D', "wifi:564", $"- 'TelkomWiFi-2F1A' (A4:91:B1:2F:1A:00) {Bars(-88)} Ch: 1 RSSI: -88 dB");
    }

    private static string Bars(int rssi) => rssi > -60 ? "▂▄▆█" : rssi > -70 ? "▂▄▆_" : rssi > -80 ? "▂▄__" : "▂___";

    private void ConnectingLog(string ssid)
    {
        if (Config.Firmware == "tasmota") Log('I', "WIF", $"Connecting to AP1 {ssid} Channel 6 BSSId 02:1A:11:F0:7C:21 in mode 11n as {Hostname}...");
        else if (Config.Firmware == "esphome") Log('I', "wifi:313", $"WiFi Connecting to '{ssid}'...");
    }

    private void Fail(string why, bool authFail = false)
    {
        SetStage(Stage.WifiFailed, why);
        if (Config.Firmware == "tasmota") Log('I', "WIF", authFail ? "Connect failed with AP incorrect password" : "Connect failed as AP cannot be reached");
        else if (Config.Firmware == "pi-agent") Print($"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} wpa_supplicant[480]: wlan0: CTRL-EVENT-{(authFail ? "SSID-TEMP-DISABLED reason=WRONG_KEY" : "NETWORK-NOT-FOUND")}");
        else Log('W', "wifi_esp32:" + (authFail ? "682" : "687"), authFail
            ? $"Event: Disconnected ssid='{Config.WifiSsid}' bssid=02:1A:11:F0:7C:21 reason='4-Way Handshake Timeout'"
            : $"Event: Disconnected ssid='{Config.WifiSsid}' reason='Probe Request Unsuccessful'");
        if (!authFail && Config.Firmware == "esphome") Log('W', "wifi:741", why);
    }

    private void ConnectedLog()
    {
        var gw = $"{_world.Config.Network.Subnet}.1";
        if (Config.Firmware == "tasmota")
        {
            Log('I', "WIF", "Connected");
            Log('I', "HTP", $"Web server active on {Hostname} with IP address {Ip}");
        }
        else if (Config.Firmware == "pi-agent")
        {
            Print($"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} dhcpcd[390]: wlan0: leased {Ip} for 86400 seconds");
            Print($"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} dhcpcd[390]: wlan0: adding default route via {gw}");
        }
        else
        {
            Log('I', "wifi:617", "WiFi Connected!");
            Log('C', "wifi:428", $"  Local MAC: {MacColon}");
            Log('C', "wifi:433", $"  IP Address: {Ip}");
            Log('C', "wifi:437", $"  Signal strength: {Rssi} dB {Bars(Rssi)}");
            Log('C', "wifi:445", $"  Gateway: {gw}  DNS1: {gw}");
        }
    }

    private void MdnsLog()
    {
        if (Config.Firmware == "tasmota")
        {
            Log('I', "MDN", "mDNS disabled in release builds; hub finds this device by MQTT discovery");
            return;
        }
        string[] services = Config.Firmware == "pi-agent"
            ? ["_has-agent._tcp:8095", "_ssh._tcp:22", "_workstation._tcp:9"]
            : ["_esphomelib._tcp:6053", "_http._tcp:80"];
        _world.MdnsRegister(Config.Id, $"{Hostname}.local", Ip!, services);
        if (Config.Firmware == "pi-agent")
            Print($"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} avahi-daemon[402]: Server startup complete. Host name is {Hostname}.local.");
        else
        {
            Log('C', "mdns:115", $"mDNS: Hostname: {Hostname}");
            Log('C', "mdns:117", "  Services: _esphomelib._tcp port 6053 (version=" + EsphomeNode.EsphomeVersion + ", mac=" + Config.Mac.ToLowerInvariant() + ", board=" + Board.PlatformBoard + ")");
        }
    }

    private void MqttLog(string what, string? detail = null)
    {
        var broker = $"{_world.Options.MqttHost}:{_world.Options.MqttPort}";
        switch (Config.Firmware, what)
        {
            case ("tasmota", "connecting"): Log('I', "MQT", "Attempting connection..."); break;
            case ("tasmota", "connected"): Log('I', "MQT", $"Connected to {broker}"); break;
            case ("tasmota", _): Log('I', "MQT", $"Connect failed to {broker}, rc -2. Retry in 10 sec"); break;
            case ("pi-agent", _): Print($"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} has-agent[412]: {(what == "connected" ? "INFO" : "WARNING")} mqtt: {what} {broker} {detail}"); break;
            case (_, "connecting"): Log('I', "mqtt:274", $"Connecting to MQTT... {broker}"); break;
            case (_, "connected"): Log('I', "mqtt:315", "MQTT Connected!"); break;
            default: Log('W', "mqtt:" + (what == "lost" ? "605" : "300"), $"MQTT Disconnected: {detail}"); break;
        }
    }

    private void WifiLostLog()
    {
        SetStage(Stage.WifiFailed, "Wi-Fi connection lost");
        if (Config.Firmware == "tasmota") Log('I', "WIF", "Connection lost, reconnecting");
        else if (Config.Firmware == "pi-agent") Print($"{DateTime.Now:MMM dd HH:mm:ss} {NodeName} wpa_supplicant[480]: wlan0: CTRL-EVENT-DISCONNECTED reason=4 locally_generated=0");
        else
        {
            Log('W', "wifi_esp32:687", "Event: Disconnected reason='Beacon Timeout'");
            Log('W', "wifi:741", "WiFi Connection lost... Reconnecting...");
        }
    }

    private int _disposed;
    private int _lifeStopped;

    /// <summary>Stops the life cycle and the MQTT pump (waiting for both) but keeps the firmware and its broker session.</summary>
    public async Task StopLifeAsync()
    {
        if (Interlocked.Exchange(ref _lifeStopped, 1) == 1) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { return; }
        _outbox.Writer.TryComplete();
        if (_runner is not null) { try { await _runner.ConfigureAwait(false); } catch { } }
        if (_pump is not null) { try { await _pump.ConfigureAwait(false); } catch { } }
    }

    /// <summary>
    /// Deleting the device: stops it, removes everything it left retained on the broker (discovery, state and availability)
    /// so the hub keeps no ghost, then disposes it. Uses its own session when connected, otherwise a short-lived client.
    /// </summary>
    public async Task RetireAsync(TimeSpan budget)
    {
        await StopLifeAsync().ConfigureAwait(false);
        using var cts = new CancellationTokenSource(budget);
        var fw = Firmware;
        SimulatedDevice? scratch = null;
        try
        {
            scratch = fw is null ? BuildFirmware() : null;
            var source = fw ?? scratch!;
            var topics = source.RetainedTopics.ToList();
            var cleared = false;
            if (fw is { IsConnected: true })
            {
                try
                {
                    // Throws if the session drops part-way, so the fallback below runs instead of leaving topics behind.
                    await fw.ClearRetainedAsync(topics, cts.Token).ConfigureAwait(false);
                    await fw.DisconnectQuietlyAsync().ConfigureAwait(false); // no last-will: it would re-create the availability topic
                    cleared = true;
                }
                catch (Exception) { /* dropped, failed or over budget: fall back to a temporary client */ }
            }
            if (!cleared)
            {
                // Leave without the last-will (it would re-create the availability topic), then clear from a client of our own.
                if (fw is not null) { try { await fw.DisconnectQuietlyAsync().ConfigureAwait(false); } catch { } }
                // The fallback still runs when the first attempt used up the budget: give it a short budget of its own.
                using var fallback = cts.IsCancellationRequested ? new CancellationTokenSource(TimeSpan.FromSeconds(3)) : CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                await SimulatedDevice.ClearRetainedWithTemporaryClientAsync(_world.Options.MqttHost, _world.Options.MqttPort,
                    source.ClientId + "-retire", topics, fallback.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* broker unreachable: nothing more we can do */ }
        finally
        {
            if (scratch is not null) { try { await scratch.DisposeAsync().ConfigureAwait(false); } catch { } }
            await DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await StopLifeAsync().ConfigureAwait(false);
        await ShutdownAsync(powerCut: false).ConfigureAwait(false);
        _cts.Dispose();
    }

    private sealed class SensorChannel
    {
        public double Lagged { get; set; }
        public double Bias { get; set; }
        public DateTimeOffset NextAt { get; set; }
    }
}
