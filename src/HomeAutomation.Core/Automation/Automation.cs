using System.Text.Json;

namespace HomeAutomation.Core.Automation;

/// <summary>Compares a capability value. Exactly one of Equals/Above/Below should be set.</summary>
public sealed record StateMatch
{
    public required string DeviceId { get; init; }
    public required string CapabilityId { get; init; }
    public JsonElement? EqualTo { get; init; }
    public double? Above { get; init; }
    public double? Below { get; init; }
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
}
