using System.Text.Json;
using HomeAutomation.Core.Engine;

namespace HomeAutomation.Core.Automation;

/// <summary>Checks a rule before it is accepted, so a typo can't silently produce a rule that never fires.</summary>
public static class AutomationValidation
{
    public const int MaxOffsetMinutes = 720;

    /// <summary>Returns null when the rule is valid, otherwise a message for the user.</summary>
    /// <param name="previous">The stored version of the rule, if any. When only the name or enabled flag changes,
    /// device ids are not checked, so a rule that refers to a forgotten device can still be paused or renamed.</param>
    /// <param name="hasLocation">Whether the home has a latitude/longitude (needed by sunrise/sunset triggers).</param>
    public static string? Validate(AutomationRule rule, DeviceRegistry registry, AutomationRule? previous = null, bool hasLocation = true)
    {
        if (string.IsNullOrWhiteSpace(rule.Id)) return "an automation needs an id";
        if (rule.Trigger is null) return "an automation needs a trigger";
        if (rule.Actions is null || rule.Actions.Count == 0) return "an automation needs at least one action";
        if (rule.CooldownMs is < 0 or > AutomationEngine.MaxDelayMs) return "cooldownMs must be between 0 and 24 hours";
        if ((rule.Name?.Length ?? 0) > 100) return "the name can be at most 100 characters";
        // Presence checks first: the comparison with the stored version below needs complete actions.
        for (var i = 0; i < rule.Actions.Count; i++)
        {
            if (rule.Actions[i] is not { } a) return $"action {i + 1} is empty";
            if (a.Value.ValueKind == JsonValueKind.Undefined) return $"action {i + 1} needs a value";
        }
        // Only the name or enabled flag changed: don't re-check devices or the location, so a rule that refers to a
        // forgotten device, or a sun rule after the location was cleared, can still be paused or renamed.
        var checkDevices = previous is null || !AutomationEngine.SameBehaviour(previous, rule);
        var devices = checkDevices ? registry : null;

        if (rule.Trigger.IsSchedule)
        {
            if (CheckSchedule(rule.Trigger, hasLocation || !checkDevices) is { } s) return s;
        }
        else if (CheckMatch(rule.Trigger, "trigger", devices) is { } t) return t;
        for (var i = 0; i < (rule.Conditions?.Count ?? 0); i++)
        {
            if (rule.Conditions![i] is not { } c) return $"condition {i + 1} is empty";
            if (c.IsSchedule || c.Days is { Count: > 0 }) return $"condition {i + 1}: time and sun can only be used in the trigger";
            if (CheckMatch(c, $"condition {i + 1}", devices) is { } e) return e;
        }

        for (var i = 0; i < rule.Actions.Count; i++)
        {
            var a = rule.Actions[i];
            var label = $"action {i + 1}";
            if (a.DelayMs is < 0 or > AutomationEngine.MaxDelayMs) return $"{label}: delayMs must be between 0 and 24 hours";
            if (CheckIds(a.DeviceId, a.CapabilityId, label, devices, out var cap) is { } e) return e;
            if (cap is null) continue; // device checks skipped
            if (!cap.Writable) return $"{label}: capability '{a.CapabilityId}' is read-only";
            // Same rules as a command from the API, so a rule can't store a value the device would reject.
            if (!CapabilityValues.TryNormalize(cap, a.Value, out _, out var valueError)) return $"{label}: {valueError}";
        }
        return null;
    }

    private static string? CheckSchedule(StateMatch m, bool hasLocation)
    {
        if (!string.IsNullOrEmpty(m.DeviceId) || !string.IsNullOrEmpty(m.CapabilityId))
            return "a time or sun trigger can't also name a device or capability";
        if (m.Time is not null && m.Sun is not null) return "a trigger can have a time or a sun event, not both";
        if (m.Time is { } time && !AutomationEngine.TryParseTime(time, out _))
            return $"trigger time '{time}' must be HH:mm (24 h), e.g. 06:30";
        if (m.Sun is { } sun)
        {
            if (!sun.Equals("sunrise", StringComparison.OrdinalIgnoreCase) && !sun.Equals("sunset", StringComparison.OrdinalIgnoreCase))
                return "trigger sun must be \"sunrise\" or \"sunset\"";
            if (m.OffsetMinutes is < -MaxOffsetMinutes or > MaxOffsetMinutes)
                return $"offsetMinutes must be between -{MaxOffsetMinutes} and {MaxOffsetMinutes}";
            if (!hasLocation) return "sunrise/sunset triggers need the home's latitude and longitude (Settings)";
        }
        else if (m.OffsetMinutes is not (null or 0)) return "offsetMinutes only applies to sunrise/sunset triggers";
        if (m.Days is { } days)
        {
            if (days.Any(d => d is < 0 or > 6)) return "trigger days must be 0 (Sunday) to 6 (Saturday)";
            if (days.Distinct().Count() != days.Count) return "trigger days must not repeat";
        }
        return null;
    }

    private static string? CheckMatch(StateMatch m, string label, DeviceRegistry? registry)
    {
        if (CheckIds(m.DeviceId, m.CapabilityId, label, registry, out _) is { } e) return e;
        if (m.Days is { Count: > 0 } || m.OffsetMinutes is not (null or 0)) return $"{label}: days and offsetMinutes need a time or sun trigger";
        if (m.EqualTo is null && m.Above is null && m.Below is null)
            return $"{label} needs equalTo, above or below";
        if (m.Above is { } above && m.Below is { } below && above >= below)
            return $"{label}: above must be less than below";
        return null;
    }

    /// <summary>Checks the ids are present and, when a registry is given, that they exist.</summary>
    private static string? CheckIds(string? deviceId, string? capabilityId, string label, DeviceRegistry? registry, out Model.Capability? capability)
    {
        capability = null;
        if (string.IsNullOrWhiteSpace(deviceId)) return $"{label} needs a deviceId";
        if (string.IsNullOrWhiteSpace(capabilityId)) return $"{label} needs a capabilityId";
        if (registry is null) return null;
        var device = registry.Get(deviceId);
        if (device is null) return $"{label}: unknown device '{deviceId}'";
        capability = device.Descriptor.FindCapability(capabilityId);
        return capability is null ? $"{label}: device '{deviceId}' has no capability '{capabilityId}'" : null;
    }
}
