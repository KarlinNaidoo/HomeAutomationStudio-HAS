using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeAutomation.Core.Automation;

/// <summary>A delayed action that is waiting to run, with the time it is due.</summary>
public sealed record PendingAction
{
    public required string Id { get; init; }
    public required string RuleId { get; init; }
    public required AutomationAction Action { get; init; }
    public required DateTimeOffset DueAt { get; init; }
}

/// <summary>
/// Keeps the delayed actions that are on their way (e.g. "geyser off in 2 hours") in a small JSON file next to the
/// automations, so a restart or redeploy replays them instead of losing them. Written atomically, like the rules.
/// </summary>
public sealed class PendingActionStore(string path, ILogger<PendingActionStore>? logger = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly Lock _gate = new();
    private readonly ILogger _logger = logger ?? NullLogger<PendingActionStore>.Instance;

    public string Path => path;

    public IReadOnlyList<PendingAction> Load()
    {
        lock (_gate)
        {
            if (!File.Exists(path)) return [];
            try
            {
                return JsonSerializer.Deserialize<List<PendingAction>>(File.ReadAllText(path), Options)?.Where(p => p?.Action is not null).ToList() ?? [];
            }
            catch (JsonException ex)
            {
                var aside = JsonAutomationStore.MoveAside(path);
                _logger.LogError(ex, "Pending actions file {Path} is unreadable; kept it as {Aside}", path, aside);
                return [];
            }
        }
    }

    public void Save(IReadOnlyList<PendingAction> pending)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
                var tmp = path + ".tmp";
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, pending, Options);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The actions still run from memory; only a restart in the meantime would lose them.
                _logger.LogError(ex, "Saving pending automation actions to {Path} failed", path);
            }
        }
    }
}
