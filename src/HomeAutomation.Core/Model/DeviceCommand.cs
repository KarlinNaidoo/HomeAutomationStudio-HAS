namespace HomeAutomation.Core.Model;

/// <summary>Request to change one capability of a device. Value type follows the capability kind.</summary>
public sealed record DeviceCommand(string DeviceId, string CapabilityId, object? Value)
{
    public string CorrelationId { get; init; } = Guid.NewGuid().ToString("N");
}

public sealed record CommandResult(bool Success, string? Error = null)
{
    public static readonly CommandResult Ok = new(true);
    public static CommandResult Fail(string error) => new(false, error);
}
