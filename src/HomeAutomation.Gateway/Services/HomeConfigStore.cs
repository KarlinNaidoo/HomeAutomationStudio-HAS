using System.Text.Json;
using HomeAutomation.Core.Automation;
using HomeAutomation.Core.Events;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeAutomation.Gateway.Services;

public sealed record Room(string Id, string Name, string Icon = "home", int Order = 0);

/// <summary>User-facing information about a device that the device itself doesn't know.</summary>
public sealed record DeviceMeta
{
    public string? Name { get; init; }
    public string? RoomId { get; init; }
    public string? Icon { get; init; }
    /// <summary>False until the user adds a newly discovered device to the home.</summary>
    public bool Adopted { get; init; }
    public bool Favourite { get; init; }
    /// <summary>Optional friendly names per component, e.g. relay1 -> "Pool pump".</summary>
    public Dictionary<string, string> ComponentNames { get; init; } = new();
}

public sealed record HomeSettings
{
    public string HomeName { get; init; } = "My Home";
    /// <summary>Electricity price per kWh, used for cost estimates.</summary>
    public double TariffPerKwh { get; init; } = 3.50;
    public string Currency { get; init; } = "ZAR";
    /// <summary>IANA time zone id (e.g. "Africa/Johannesburg"), also used by the analytics service.</summary>
    public string TimeZone { get; init; } = "Africa/Johannesburg";
    /// <summary>Where the home is, for sunrise/sunset triggers. Null until set.</summary>
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
}

public sealed record HomeConfig
{
    public List<Room> Rooms { get; init; } = [];
    public Dictionary<string, DeviceMeta> Devices { get; init; } = new();
    public HomeSettings Settings { get; init; } = new();

    public static HomeConfig Default() => new()
    {
        Rooms =
        [
            new("living-room", "Living room", "sofa", 0),
            new("kitchen", "Kitchen", "chef", 1),
            new("bedroom", "Bedroom", "bed", 2),
            new("outside", "Outside", "tree", 3),
        ],
    };
}

/// <summary>
/// Rooms, device placement and settings, kept in memory and persisted atomically to data/home.json.
/// All mutations are serialised and announce a <see cref="HomeConfigChangedEvent"/>.
/// </summary>
public sealed class HomeConfigStore
{
    private static readonly JsonSerializerOptions Options = Json.Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
    private readonly string _path;
    private readonly IEventBus _bus;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile HomeConfig _config;

    public HomeConfigStore(string path, IEventBus bus, ILogger<HomeConfigStore>? logger = null)
    {
        _path = path;
        _bus = bus;
        _config = Load(path, logger ?? (ILogger)NullLogger<HomeConfigStore>.Instance);
    }

    public HomeConfig Current => _config;

    private static HomeConfig Load(string path, ILogger logger)
    {
        if (!File.Exists(path)) return HomeConfig.Default();
        try { return JsonSerializer.Deserialize<HomeConfig>(File.ReadAllText(path), Options) ?? HomeConfig.Default(); }
        catch (JsonException ex)
        {
            // Never silently overwrite the user's rooms and names: keep the unreadable file for recovery.
            var aside = JsonAutomationStore.MoveAside(path);
            logger.LogError(ex, "Home config {Path} is unreadable; kept it as {Aside} and started with defaults", path, aside);
            return HomeConfig.Default();
        }
    }

    public async Task<HomeConfig> UpdateAsync(Func<HomeConfig, HomeConfig> change, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var next = change(_config);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var tmp = _path + ".tmp";
            await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, next, Options, CancellationToken.None);
                stream.Flush(flushToDisk: true); // data on disk before the rename, or a power cut can leave an empty file
            }
            File.Move(tmp, _path, overwrite: true);
            _config = next;
        }
        finally
        {
            _gate.Release();
        }
        _bus.Publish(new HomeConfigChangedEvent());
        return _config;
    }

    public Task<HomeConfig> UpdateDeviceAsync(string deviceId, Func<DeviceMeta, DeviceMeta> change, CancellationToken ct = default)
        => UpdateAsync(c =>
        {
            var devices = new Dictionary<string, DeviceMeta>(c.Devices);
            devices[deviceId] = change(devices.GetValueOrDefault(deviceId) ?? new DeviceMeta());
            return c with { Devices = devices };
        }, ct);
}
