using System.Collections.Concurrent;
using System.Collections.Immutable;
using HomeAutomation.Core.Events;
using HomeAutomation.Core.Model;

namespace HomeAutomation.Core.Engine;

/// <summary>
/// Single source of truth for devices and their live state. Readers get immutable snapshots
/// without locking; writers update per-device under a tiny per-device lock and publish
/// only real changes to the event bus (de-duplication keeps the bus quiet).
/// </summary>
public sealed class DeviceRegistry(IEventBus bus, TimeProvider? time = null)
{
    private readonly ConcurrentDictionary<string, Entry> _devices = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public IReadOnlyCollection<DeviceSnapshot> All() => _devices.Values.Select(e => e.Snapshot).ToArray();

    public DeviceSnapshot? Get(string deviceId) => _devices.TryGetValue(deviceId, out var e) ? e.Snapshot : null;

    public int Count => _devices.Count;

    public void Upsert(DeviceDescriptor descriptor)
    {
        var now = _time.GetUtcNow();
        var added = false;
        var entry = _devices.GetOrAdd(descriptor.Id, _ =>
        {
            added = true;
            return new Entry(new DeviceSnapshot(descriptor, true, now, ImmutableDictionary<string, object?>.Empty));
        });

        if (!added)
        {
            lock (entry)
            {
                if (entry.Snapshot.Descriptor == descriptor || DescriptorEquals(entry.Snapshot.Descriptor, descriptor))
                    return;
                // Keep state for capabilities that still exist.
                var kept = entry.Snapshot.State.Where(kv => descriptor.FindCapability(kv.Key) is not null)
                    .ToImmutableDictionary();
                entry.Snapshot = entry.Snapshot with { Descriptor = descriptor, State = kept };
            }
        }
        bus.Publish(new DeviceAddedEvent(descriptor) { Timestamp = now });
    }

    public bool Remove(string deviceId)
    {
        if (!_devices.TryRemove(deviceId, out _)) return false;
        bus.Publish(new DeviceRemovedEvent(deviceId) { Timestamp = _time.GetUtcNow() });
        return true;
    }

    /// <summary>Apply a partial state update. Returns the capabilities that actually changed.</summary>
    public IReadOnlyDictionary<string, object?> ApplyState(string deviceId, IReadOnlyDictionary<string, object?> changes)
    {
        if (!_devices.TryGetValue(deviceId, out var entry)) return ImmutableDictionary<string, object?>.Empty;
        var now = _time.GetUtcNow();
        Dictionary<string, object?>? diff = null;
        var becameOnline = false;
        var wasStale = false;
        lock (entry)
        {
            var snap = entry.Snapshot;
            var builder = snap.State.ToImmutableDictionary().ToBuilder();
            foreach (var (key, value) in changes)
            {
                if (snap.Descriptor.FindCapability(key) is null) continue;
                if (snap.State.TryGetValue(key, out var old) && ValueEquals(old, value)) continue;
                builder[key] = value;
                (diff ??= new())[key] = value;
            }
            becameOnline = !snap.Online;
            wasStale = snap.Stale;
            entry.Snapshot = snap with
            {
                State = diff is null ? snap.State : builder.ToImmutable(),
                LastSeen = now,
                Online = true,
                Stale = false,
            };
        }
        if (becameOnline || wasStale) bus.Publish(new AvailabilityChangedEvent(deviceId, true) { OnlineChanged = becameOnline, Timestamp = now });
        if (diff is null) return ImmutableDictionary<string, object?>.Empty;
        bus.Publish(new StateChangedEvent(deviceId, diff) { Timestamp = now });
        return diff;
    }

    public void SetAvailability(string deviceId, bool online)
    {
        if (!_devices.TryGetValue(deviceId, out var entry)) return;
        var now = _time.GetUtcNow();
        bool onlineChanged;
        lock (entry)
        {
            // "online" is a sign of life ("offline" usually comes from the broker's last will, not the device).
            onlineChanged = entry.Snapshot.Online != online;
            var changed = onlineChanged || (online && entry.Snapshot.Stale);
            entry.Snapshot = entry.Snapshot with
            {
                Online = online,
                LastSeen = online ? now : entry.Snapshot.LastSeen,
                Stale = !online && entry.Snapshot.Stale,
            };
            if (!changed) return;
        }
        bus.Publish(new AvailabilityChangedEvent(deviceId, online) { OnlineChanged = onlineChanged, Timestamp = now });
    }

    /// <summary>Sets the advisory stale flag (silent for too long). Does not change Online.</summary>
    public void SetStale(string deviceId, bool stale)
    {
        if (!_devices.TryGetValue(deviceId, out var entry)) return;
        bool online;
        lock (entry)
        {
            if (entry.Snapshot.Stale == stale) return;
            entry.Snapshot = entry.Snapshot with { Stale = stale };
            online = entry.Snapshot.Online;
        }
        bus.Publish(new AvailabilityChangedEvent(deviceId, online) { Stale = stale, OnlineChanged = false, Timestamp = _time.GetUtcNow() });
    }

    internal static bool ValueEquals(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is double da && b is double db) return Math.Abs(da - db) < 1e-9;
        return a.Equals(b);
    }

    private static bool DescriptorEquals(DeviceDescriptor a, DeviceDescriptor b)
        => a.Id == b.Id && a.Name == b.Name && a.AdapterId == b.AdapterId && a.Manufacturer == b.Manufacturer
           && a.Model == b.Model && a.Firmware == b.Firmware
           && a.Capabilities.SequenceEqual(b.Capabilities, CapabilityComparer.Instance)
           && a.Metadata.Count == b.Metadata.Count && !a.Metadata.Except(b.Metadata).Any();

    private sealed class CapabilityComparer : IEqualityComparer<Capability>
    {
        public static readonly CapabilityComparer Instance = new();
        public bool Equals(Capability? x, Capability? y)
            => x is not null && y is not null && x with { Options = null } == y with { Options = null }
               && (x.Options ?? []).SequenceEqual(y.Options ?? []);
        public int GetHashCode(Capability obj) => obj.Id.GetHashCode();
    }

    private sealed class Entry(DeviceSnapshot snapshot)
    {
        public DeviceSnapshot Snapshot = snapshot;
    }
}
