using System.Text.Json;
using HomeAutomation.Core.Engine;

namespace HomeAutomation.Core.Automation;

/// <summary>Checks a rule before it is accepted, so a typo can't silently produce a rule that never fires.</summary>
public static class AutomationValidation
{
    /// <summary>Returns null when the rule is valid, otherwise a message for the user.</summary>
    public static string? Validate(AutomationRule rule, DeviceRegistry registry)
    {
        if (string.IsNullOrWhiteSpace(rule.Id)) return "an automation needs an id";
        if (rule.Trigger is null) return "an automation needs a trigger";
        if (rule.Actions is null || rule.Actions.Count == 0) return "an automation needs at least one action";
        if (rule.CooldownMs is < 0 or > AutomationEngine.MaxDelayMs) return "cooldownMs must be between 0 and 24 hours";

        if (CheckMatch(rule.Trigger, "trigger", registry) is { } t) return t;
        for (var i = 0; i < (rule.Conditions?.Count ?? 0); i++)
            if (rule.Conditions![i] is not { } c) return $"condition {i + 1} is empty";
            else if (CheckMatch(c, $"condition {i + 1}", registry) is { } e) return e;

        for (var i = 0; i < rule.Actions.Count; i++)
        {
            var a = rule.Actions[i];
            var label = $"action {i + 1}";
            if (a is null) return $"{label} is empty";
            if (CheckIds(a.DeviceId, a.CapabilityId, label, registry, out var cap) is { } e) return e;
            if (!cap!.Writable) return $"{label}: capability '{a.CapabilityId}' is read-only";
            if (a.Value.ValueKind == JsonValueKind.Undefined) return $"{label} needs a value";
            if (a.DelayMs is < 0 or > AutomationEngine.MaxDelayMs) return $"{label}: delayMs must be between 0 and 24 hours";
        }
        return null;
    }

    private static string? CheckMatch(StateMatch m, string label, DeviceRegistry registry)
    {
        if (CheckIds(m.DeviceId, m.CapabilityId, label, registry, out _) is { } e) return e;
        if (m.EqualTo is null && m.Above is null && m.Below is null)
            return $"{label} needs equalTo, above or below";
        if (m.Above is { } above && m.Below is { } below && above >= below)
            return $"{label}: above must be less than below";
        return null;
    }

    private static string? CheckIds(string? deviceId, string? capabilityId, string label, DeviceRegistry registry, out Model.Capability? capability)
    {
        capability = null;
        if (string.IsNullOrWhiteSpace(deviceId)) return $"{label} needs a deviceId";
        if (string.IsNullOrWhiteSpace(capabilityId)) return $"{label} needs a capabilityId";
        var device = registry.Get(deviceId);
        if (device is null) return $"{label}: unknown device '{deviceId}'";
        capability = device.Descriptor.FindCapability(capabilityId);
        return capability is null ? $"{label}: device '{deviceId}' has no capability '{capabilityId}'" : null;
    }
}
