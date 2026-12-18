using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeAutomation.Sandbox.World;

public sealed record HubStatus(bool HubReachable, bool AnalyticsReachable, int HubDevices, string? Error, DateTimeOffset? CheckedAt);

/// <summary>
/// Watches the real hub from the outside, the way a person would: does the device show up in the engine,
/// is it online, and is its data landing in storage (analytics / TimescaleDB)?
/// </summary>
public sealed class HubProbe(SandboxWorld world, IHttpClientFactory http, IOptions<SandboxOptions> options, ILogger<HubProbe> log) : BackgroundService
{
    private readonly SandboxOptions _o = options.Value;
    private DateTimeOffset _lastStorageCheck = DateTimeOffset.MinValue;
    public HubStatus Status { get; private set; } = new(false, false, 0, "Not checked yet", null);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try { await CheckAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogDebug(ex, "Hub check failed"); }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        var client = http.CreateClient("hub");
        Dictionary<string, JsonElement> hubDevices;
        try
        {
            using var doc = JsonDocument.Parse(await client.GetStringAsync($"{_o.HubUrl.TrimEnd('/')}/api/devices", ct).ConfigureAwait(false));
            hubDevices = doc.RootElement.EnumerateArray()
                .Select(e => e.Clone())
                .Where(e => e.TryGetProperty("descriptor", out var d) && d.TryGetProperty("id", out _))
                .ToDictionary(e => e.GetProperty("descriptor").GetProperty("id").GetString()!);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Status = Status with { HubReachable = false, Error = $"Hub not reachable at {_o.HubUrl}: {ex.Message}", CheckedAt = DateTimeOffset.UtcNow };
            foreach (var d in world.Devices) d.Hub = null;
            return;
        }

        var checkStorage = (DateTimeOffset.UtcNow - _lastStorageCheck).TotalSeconds >= 8;
        var analyticsOk = Status.AnalyticsReachable;
        if (checkStorage) _lastStorageCheck = DateTimeOffset.UtcNow;

        foreach (var d in world.Devices)
        {
            if (!hubDevices.TryGetValue(d.HubId, out var e))
            {
                d.Hub = new HubView(false, false, 0, d.Hub?.StoredPoints ?? 0, null, null, null);
                continue;
            }
            var caps = e.GetProperty("descriptor").GetProperty("capabilities").EnumerateArray().ToList();
            var online = e.TryGetProperty("online", out var on) && on.GetBoolean();
            DateTimeOffset? lastSeen = e.TryGetProperty("lastSeen", out var ls) && ls.TryGetDateTimeOffset(out var t) ? t : null;
            var state = e.TryGetProperty("state", out var st)
                ? st.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone())
                : null;
            var stored = d.Hub?.StoredPoints ?? 0;
            var storedCap = d.Hub?.StoredCapability;
            if (checkStorage && caps.Count > 0)
            {
                var cap = PreferredCapability(caps);
                storedCap = cap.GetProperty("id").GetString();
                try
                {
                    var url = $"{_o.AnalyticsUrl.TrimEnd('/')}/history/{Uri.EscapeDataString(d.HubId)}/{Uri.EscapeDataString(storedCap!)}?hours=24";
                    using var hist = JsonDocument.Parse(await client.GetStringAsync(url, ct).ConfigureAwait(false));
                    stored = hist.RootElement.GetProperty("points").GetArrayLength();
                    analyticsOk = true;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    analyticsOk = false;
                }
            }
            d.Hub = new HubView(true, online, caps.Count, stored, storedCap, lastSeen, state);
        }
        Status = new HubStatus(true, analyticsOk, hubDevices.Count, null, DateTimeOffset.UtcNow);
    }

    /// <summary>The capability whose history best shows data flowing: temperature, then power, then any measurement.</summary>
    private static JsonElement PreferredCapability(List<JsonElement> caps)
    {
        string Id(JsonElement c) => c.GetProperty("id").GetString() ?? "";
        bool Measurement(JsonElement c) => c.GetProperty("kind").GetString() == "measurement";
        foreach (var want in new[] { "temperature", "_power", "moisture", "pressure" })
            foreach (var c in caps)
                if (Measurement(c) && Id(c).Contains(want, StringComparison.OrdinalIgnoreCase)) return c;
        foreach (var c in caps)
            if (Measurement(c) && !Id(c).Contains("wifi", StringComparison.OrdinalIgnoreCase) && !Id(c).Contains("uptime", StringComparison.OrdinalIgnoreCase)) return c;
        return caps[0];
    }
}
