namespace HomeAutomation.Core.Model;

/// <summary>Static description of a device, produced by an adapter during discovery.</summary>
public sealed record DeviceDescriptor
{
    /// <summary>Globally unique id, prefixed by adapter (e.g. "tasmota:A1B2C3D4E5F6").</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string AdapterId { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? Firmware { get; init; }
    public required IReadOnlyList<Capability> Capabilities { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    public Capability? FindCapability(string capabilityId)
    {
        foreach (var c in Capabilities)
            if (string.Equals(c.Id, capabilityId, StringComparison.Ordinal)) return c;
        return null;
    }
}

/// <summary>Immutable snapshot of a device's live state.</summary>
/// <param name="Stale">Advisory: the device has been silent for longer than expected. It stays online (only its
/// availability topic / LWT can take it offline) and still accepts commands.</param>
public sealed record DeviceSnapshot(
    DeviceDescriptor Descriptor,
    bool Online,
    DateTimeOffset LastSeen,
    IReadOnlyDictionary<string, object?> State,
    bool Stale = false);
