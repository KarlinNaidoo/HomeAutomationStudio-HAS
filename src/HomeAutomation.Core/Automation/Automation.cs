using System.Text.Json;

namespace HomeAutomation.Core.Automation;

/// <summary>
/// Compares a capability value. Exactly one of Equals/Above/Below should be set.
/// As a rule's trigger it may instead be a schedule: <see cref="Time"/> or <see cref="Sun"/> (with optional
/// <see cref="Days"/>); then DeviceId/CapabilityId stay empty and EqualTo/Above/Below are ignored.
/// </summary>
public sealed record StateMatch
{
    public string DeviceId { get; init; } = "";
    public string CapabilityId { get; init; } = "";
    public JsonElement? EqualTo { get; init; }
    public double? Above { get; init; }
    public double? Below { get; init; }

    /// <summary>Schedule trigger: local time of day "HH:mm" (24 h) in the home's time zone.</summary>
    public string? Time { get; init; }
    /// <summary>Schedule trigger: "sunrise" or "sunset" at the home's latitude/longitude.</summary>
    public string? Sun { get; init; }
    /// <summary>Minutes after (positive) or before (negative) the sun event.</summary>
    public int? OffsetMinutes { get; init; }
    /// <summary>Days the schedule runs on, 0 = Sunday .. 6 = Saturday. Empty or missing = every day.</summary>
    public IReadOnlyList<int>? Days { get; init; }

    public bool IsSchedule => Time is not null || Sun is not null;
}

public sealed record AutomationAction
{
    public required string DeviceId { get; init; }
    public required string CapabilityId { get; init; }
    public JsonElement Value { get; init; }
    /// <summary>Optional delay before this action runs.</summary>
    public int DelayMs { get; init; }
}

public sealed record AutomationRule
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public required StateMatch Trigger { get; init; }
    public IReadOnlyList<StateMatch> Conditions { get; init; } = [];
    public required IReadOnlyList<AutomationAction> Actions { get; init; }
    /// <summary>Minimum time between two runs.</summary>
    public int CooldownMs { get; init; }

    /// <summary>Every device the rule refers to (trigger, conditions, actions).</summary>
    public IEnumerable<string> ReferencedDevices()
    {
        var ids = new List<string>();
        if (Trigger is { IsSchedule: false, DeviceId: { Length: > 0 } t }) ids.Add(t);
        foreach (var c in Conditions ?? []) if (c?.DeviceId is { Length: > 0 } d) ids.Add(d);
        foreach (var a in Actions ?? []) if (a?.DeviceId is { Length: > 0 } d) ids.Add(d);
        return ids.Distinct(StringComparer.Ordinal);
    }
}

/// <summary>Where the home is and which time zone it lives in, for schedule triggers.</summary>
public sealed record ScheduleContext(TimeZoneInfo Zone, double? Latitude = null, double? Longitude = null)
{
    public static readonly ScheduleContext Utc = new(TimeZoneInfo.Utc);
}
