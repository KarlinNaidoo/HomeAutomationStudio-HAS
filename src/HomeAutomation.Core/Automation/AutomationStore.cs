using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeAutomation.Core.Automation;

/// <summary>
/// Stores rules as a JSON file, written atomically (temp file, flushed to disk, then renamed) so a power cut never
/// corrupts it. A file that can't be read is kept aside as *.corrupt-&lt;timestamp&gt; instead of being overwritten.
/// </summary>
public sealed class JsonAutomationStore(string path, ILogger<JsonAutomationStore>? logger = null, TimeProvider? time = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger _logger = logger ?? NullLogger<JsonAutomationStore>.Instance;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Loads the saved rules. A corrupt file is moved aside and logged, and an empty list is returned, so the hub still starts.</summary>
    public async Task<IReadOnlyList<AutomationRule>> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return [];
            try
            {
                List<AutomationRule>? rules;
                await using (var stream = File.OpenRead(path))
                    rules = await JsonSerializer.DeserializeAsync<List<AutomationRule>>(stream, Options, ct).ConfigureAwait(false);
                return rules?.Where(r => r is not null).ToList() ?? [];
            }
            catch (JsonException ex)
            {
                var aside = MoveAside(path, _time);
                _logger.LogError(ex, "Automations file {Path} is unreadable; kept it as {Aside} and started with no automations", path, aside);
                return [];
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SaveAsync(IEnumerable<AutomationRule> rules, CancellationToken ct = default)
    {
        var list = rules.ToList();
        return SaveAsync(() => list, ct);
    }

    /// <summary>
    /// Saves the rules returned by <paramref name="snapshot"/>, taken inside the write lock: concurrent saves can't
    /// write an older snapshot over a newer one.
    /// </summary>
    public async Task SaveAsync(Func<IEnumerable<AutomationRule>> snapshot, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rules = snapshot().ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var tmp = path + ".tmp";
            await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, rules, Options, CancellationToken.None).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Renames an unreadable file to &lt;path&gt;.corrupt-&lt;UTC timestamp&gt; and returns the new name.</summary>
    public static string MoveAside(string path, TimeProvider? time = null)
    {
        var stamp = (time ?? TimeProvider.System).GetUtcNow().ToString("yyyyMMddTHHmmssfffZ");
        var aside = $"{path}.corrupt-{stamp}";
        for (var i = 1; File.Exists(aside); i++) aside = $"{path}.corrupt-{stamp}-{i}";
        File.Move(path, aside);
        return aside;
    }
}
