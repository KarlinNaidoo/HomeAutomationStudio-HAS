using System.Text.Json.Serialization;
using HomeAutomation.Core.Model;

namespace HomeAutomation.Core.Events;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(DeviceAddedEvent), "device_added")]
[JsonDerivedType(typeof(DeviceRemovedEvent), "device_removed")]
[JsonDerivedType(typeof(StateChangedEvent), "state_changed")]
[JsonDerivedType(typeof(AvailabilityChangedEvent), "availability_changed")]
[JsonDerivedType(typeof(CommandIssuedEvent), "command_issued")]
[JsonDerivedType(typeof(AutomationTriggeredEvent), "automation_triggered")]
[JsonDerivedType(typeof(HomeConfigChangedEvent), "home_config_changed")]
[JsonDerivedType(typeof(AutomationsChangedEvent), "automations_changed")]
public abstract record HomeEvent
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record DeviceAddedEvent(DeviceDescriptor Device) : HomeEvent;
public sealed record DeviceRemovedEvent(string DeviceId) : HomeEvent;

/// <summary>Only the capabilities whose values actually changed are included.</summary>
public sealed record StateChangedEvent(string DeviceId, IReadOnlyDictionary<string, object?> Changes) : HomeEvent;

/// <summary>Online changed, or (with the same Online value) the advisory <see cref="Stale"/> flag changed.</summary>
public sealed record AvailabilityChangedEvent(string DeviceId, bool Online) : HomeEvent
{
    public bool Stale { get; init; }
    /// <summary>False when only the stale flag changed: not an online/offline transition (history skips these).</summary>
    public bool OnlineChanged { get; init; } = true;
}
public sealed record CommandIssuedEvent(DeviceCommand Command, CommandResult Result, string Source) : HomeEvent;
public sealed record AutomationTriggeredEvent(string AutomationId, string TriggerDeviceId) : HomeEvent;

/// <summary>Rooms, device names/placement or home settings changed; clients refetch /api/home.</summary>
public sealed record HomeConfigChangedEvent : HomeEvent;

/// <summary>An automation was created, changed or deleted; clients refetch /api/automations.</summary>
public sealed record AutomationsChangedEvent : HomeEvent;
