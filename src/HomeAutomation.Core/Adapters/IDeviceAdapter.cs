using HomeAutomation.Core.Model;
using Microsoft.Extensions.Logging;

namespace HomeAutomation.Core.Adapters;

/// <summary>
/// The published adapter contract. An adapter translates one protocol or ecosystem into the
/// capability model. It must:
/// <list type="number">
/// <item>discover devices and report them via <see cref="IAdapterContext.DeviceDiscoveredAsync"/>,</item>
/// <item>describe each device's capabilities in its <see cref="DeviceDescriptor"/>,</item>
/// <item>publish state changes via <see cref="IAdapterContext.StateChangedAsync"/>,</item>
/// <item>accept commands through <see cref="ExecuteAsync"/>,</item>
/// <item>report its own health through <see cref="GetHealth"/>.</item>
/// </list>
/// Adapters must never block the caller: long work belongs on their own tasks.
/// </summary>
public interface IDeviceAdapter : IAsyncDisposable
{
    /// <summary>Stable adapter id, also used as device id prefix (e.g. "esphome", "tasmota").</summary>
    string Id { get; }

    Task StartAsync(IAdapterContext context, CancellationToken cancellationToken);

    /// <summary>Ask the adapter to actively look for new devices (where the protocol allows it).</summary>
    Task ScanAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task<CommandResult> ExecuteAsync(DeviceCommand command, DeviceDescriptor device, CancellationToken cancellationToken);

    AdapterHealth GetHealth();
}

public interface IAdapterContext
{
    ILogger Logger { get; }
    ValueTask DeviceDiscoveredAsync(DeviceDescriptor descriptor);
    ValueTask DeviceRemovedAsync(string deviceId);
    ValueTask StateChangedAsync(string deviceId, IReadOnlyDictionary<string, object?> changes);
    ValueTask AvailabilityChangedAsync(string deviceId, bool online);
}

public enum HealthStatus { Healthy, Degraded, Unhealthy }

public sealed record AdapterHealth(HealthStatus Status, string? Detail = null, int DeviceCount = 0)
{
    public static AdapterHealth Healthy(int devices, string? detail = null) => new(HealthStatus.Healthy, detail, devices);
}
