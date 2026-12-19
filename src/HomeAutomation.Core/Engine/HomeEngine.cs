using System.Collections.Concurrent;
using System.Diagnostics;
using HomeAutomation.Core.Adapters;
using HomeAutomation.Core.Events;
using HomeAutomation.Core.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeAutomation.Core.Engine;

/// <summary>
/// Hosts adapters, owns the registry and routes commands. Each adapter is isolated: a crash
/// in one adapter is caught, logged and reported as unhealthy without affecting others.
/// </summary>
public sealed class HomeEngine : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, IDeviceAdapter> _adapters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _startErrors = new(StringComparer.Ordinal);
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;

    public HomeEngine(IEventBus bus, DeviceRegistry registry, ILoggerFactory? loggerFactory = null)
    {
        Bus = bus;
        Registry = registry;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<HomeEngine>();
    }

    public IEventBus Bus { get; }
    public DeviceRegistry Registry { get; }
    public IReadOnlyCollection<IDeviceAdapter> Adapters => _adapters.Values.ToArray();

    public async Task AddAdapterAsync(IDeviceAdapter adapter, CancellationToken ct = default)
    {
        if (!_adapters.TryAdd(adapter.Id, adapter))
            throw new InvalidOperationException($"Adapter '{adapter.Id}' already registered");
        var ctx = new Context(this, adapter.Id, _loggerFactory.CreateLogger($"Adapter.{adapter.Id}"));
        try
        {
            await adapter.StartAsync(ctx, ct).ConfigureAwait(false);
            _logger.LogInformation("Adapter {Adapter} started", adapter.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _startErrors[adapter.Id] = ex.Message;
            _logger.LogError(ex, "Adapter {Adapter} failed to start", adapter.Id);
        }
    }

    public async Task<CommandResult> ExecuteAsync(DeviceCommand command, string source, CancellationToken ct = default)
    {
        var result = await ExecuteCoreAsync(command, ct).ConfigureAwait(false);
        Bus.Publish(new CommandIssuedEvent(command, result, source));
        return result;
    }

    private async Task<CommandResult> ExecuteCoreAsync(DeviceCommand command, CancellationToken ct)
    {
        var snap = Registry.Get(command.DeviceId);
        if (snap is null) return CommandResult.Fail($"unknown device '{command.DeviceId}'");
        var cap = snap.Descriptor.FindCapability(command.CapabilityId);
        if (cap is null) return CommandResult.Fail($"unknown capability '{command.CapabilityId}'");
        if (!cap.Writable) return CommandResult.Fail($"capability '{cap.Id}' is read-only");
        if (!CapabilityValues.TryNormalize(cap, command.Value, out var value, out var error))
            return CommandResult.Fail(error!);
        if (value is "toggle")
            value = !(snap.State.TryGetValue(cap.Id, out var cur) && cur is true);
        if (!snap.Online) return CommandResult.Fail("device is offline");
        if (!_adapters.TryGetValue(snap.Descriptor.AdapterId, out var adapter))
            return CommandResult.Fail($"adapter '{snap.Descriptor.AdapterId}' not loaded");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var sw = Stopwatch.StartNew();
            // WaitAsync enforces the timeout even if a misbehaving adapter ignores its token.
            var result = await adapter.ExecuteAsync(command with { Value = value }, snap.Descriptor, timeout.Token)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            _logger.LogDebug("Command {Device}/{Cap} took {Ms:F2} ms", command.DeviceId, command.CapabilityId, sw.Elapsed.TotalMilliseconds);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CommandResult.Fail("adapter timed out");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Adapter {Adapter} threw while executing a command", adapter.Id);
            return CommandResult.Fail("adapter error: " + ex.Message);
        }
    }

    /// <summary>Forgets a device: its adapter drops it (so it can re-announce as new) and it leaves the registry.</summary>
    public async Task<bool> ForgetDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        var adapterId = Registry.Get(deviceId)?.Descriptor.AdapterId ?? deviceId.Split(':')[0];
        // Registry first: a message that arrives while the adapter forgets re-announces the device as new, and that
        // fresh announcement must not be removed afterwards.
        var removed = Registry.Remove(deviceId);
        if (_adapters.TryGetValue(adapterId, out var adapter))
        {
            try { await adapter.ForgetAsync(deviceId, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Adapter {Adapter} failed to forget {Device}", adapterId, deviceId);
            }
        }
        return removed;
    }

    public IReadOnlyDictionary<string, AdapterHealth> Health()
    {
        var result = new Dictionary<string, AdapterHealth>();
        foreach (var (id, adapter) in _adapters)
        {
            if (_startErrors.TryGetValue(id, out var err)) { result[id] = new AdapterHealth(HealthStatus.Unhealthy, err); continue; }
            try { result[id] = adapter.GetHealth(); }
            catch (Exception ex) { result[id] = new AdapterHealth(HealthStatus.Unhealthy, ex.Message); }
        }
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var a in _adapters.Values)
        {
            try { await a.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Adapter {Adapter} failed to dispose", a.Id); }
        }
        _adapters.Clear();
    }

    private sealed class Context(HomeEngine engine, string adapterId, ILogger logger) : IAdapterContext
    {
        public ILogger Logger { get; } = logger;

        public ValueTask DeviceDiscoveredAsync(DeviceDescriptor descriptor)
        {
            if (descriptor.AdapterId != adapterId)
                throw new ArgumentException($"Adapter '{adapterId}' tried to register a device for '{descriptor.AdapterId}'");
            engine.Registry.Upsert(descriptor);
            return ValueTask.CompletedTask;
        }

        public ValueTask DeviceRemovedAsync(string deviceId)
        {
            engine.Registry.Remove(deviceId);
            return ValueTask.CompletedTask;
        }

        public ValueTask StateChangedAsync(string deviceId, IReadOnlyDictionary<string, object?> changes)
        {
            engine.Registry.ApplyState(deviceId, changes);
            return ValueTask.CompletedTask;
        }

        public ValueTask AvailabilityChangedAsync(string deviceId, bool online)
        {
            engine.Registry.SetAvailability(deviceId, online);
            return ValueTask.CompletedTask;
        }

        public ValueTask StaleChangedAsync(string deviceId, bool stale)
        {
            engine.Registry.SetStale(deviceId, stale);
            return ValueTask.CompletedTask;
        }
    }
}
