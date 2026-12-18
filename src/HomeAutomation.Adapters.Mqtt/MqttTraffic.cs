namespace HomeAutomation.Adapters.Mqtt;

public sealed record MqttTrafficEntry(long Seq, DateTimeOffset Time, string Direction, string Topic, string Payload, bool Retained);

/// <summary>
/// Ring buffer of the most recent MQTT messages the hub received or sent, so the UI can show
/// live traffic without its own broker connection.
/// </summary>
public sealed class MqttTraffic(int capacity = 400, TimeProvider? clock = null)
{
    private const int MaxPayload = 2048;
    private readonly MqttTrafficEntry?[] _ring = new MqttTrafficEntry?[capacity];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private long _seq;

    public int Capacity => _ring.Length;

    public void Record(string direction, string topic, string payload, bool retained)
    {
        if (payload.Length > MaxPayload) payload = payload[..MaxPayload] + "…";
        lock (_gate)
        {
            var seq = ++_seq;
            _ring[seq % _ring.Length] = new MqttTrafficEntry(seq, _clock.GetUtcNow(), direction, topic, payload, retained);
        }
    }

    /// <summary>Entries newer than <paramref name="after"/>, oldest first.</summary>
    public IReadOnlyList<MqttTrafficEntry> Since(long after = 0)
    {
        lock (_gate)
        {
            var from = Math.Max(after + 1, _seq - _ring.Length + 1);
            var list = new List<MqttTrafficEntry>((int)Math.Max(0, _seq - from + 1));
            for (var s = Math.Max(1, from); s <= _seq; s++)
                if (_ring[s % _ring.Length] is { } e && e.Seq == s) list.Add(e);
            return list;
        }
    }
}
