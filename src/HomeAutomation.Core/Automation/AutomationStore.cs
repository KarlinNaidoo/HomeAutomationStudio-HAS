using System.Text.Json;

namespace HomeAutomation.Core.Automation;

/// <summary>Stores rules as a JSON file, written atomically (temp file + rename) so a power cut never corrupts it.</summary>
public sealed class JsonAutomationStore(string path)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<AutomationRule>> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(path)) return [];
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<List<AutomationRule>>(stream, Options, ct).ConfigureAwait(false) ?? [];
    }

    public async Task SaveAsync(IEnumerable<AutomationRule> rules, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var tmp = path + ".tmp";
            await using (var stream = File.Create(tmp))
                await JsonSerializer.SerializeAsync(stream, rules.ToList(), Options, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }
}
