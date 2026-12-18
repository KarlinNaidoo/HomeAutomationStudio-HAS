using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeAutomation.Core.Events;

public interface IEventBus
{
    /// <summary>Publish without blocking. Each subscriber has its own bounded queue.</summary>
    void Publish(HomeEvent evt);

    /// <summary>Subscribe; dispose the result to unsubscribe. Handler runs on a dedicated reader task per subscriber.</summary>
    IDisposable Subscribe(string name, Func<HomeEvent, ValueTask> handler, int capacity = 4096);
}

/// <summary>
/// Lock-free fan-out bus. A slow subscriber can never slow down the publisher or other
/// subscribers: each subscriber has a bounded channel and, when full, the oldest event is
/// dropped and counted.
/// </summary>
public sealed class InMemoryEventBus(ILogger<InMemoryEventBus>? logger = null) : IEventBus, IDisposable
{
    private readonly ILogger _logger = logger ?? NullLogger<InMemoryEventBus>.Instance;
    private volatile Subscription[] _subscriptions = [];
    private readonly Lock _gate = new();

    public long PublishedCount => Interlocked.Read(ref _published);
    private long _published;

    public void Publish(HomeEvent evt)
    {
        Interlocked.Increment(ref _published);
        foreach (var s in _subscriptions)
        {
            if (s.Channel.Writer.TryWrite(evt)) continue;
            // Queue full: drop the oldest event so the subscriber always converges on the newest state.
            if (s.Channel.Reader.TryRead(out _)) Interlocked.Increment(ref s.Dropped);
            if (!s.Channel.Writer.TryWrite(evt)) Interlocked.Increment(ref s.Dropped);
        }
    }

    public IDisposable Subscribe(string name, Func<HomeEvent, ValueTask> handler, int capacity = 4096)
    {
        var sub = new Subscription(this, name, handler, capacity);
        lock (_gate) _subscriptions = [.. _subscriptions, sub];
        sub.Start();
        return sub;
    }

    public IReadOnlyDictionary<string, long> DroppedPerSubscriber()
        => _subscriptions.ToDictionary(s => s.Name, s => Interlocked.Read(ref s.Dropped));

    private void Remove(Subscription sub)
    {
        lock (_gate) _subscriptions = [.. _subscriptions.Where(s => s != sub)];
    }

    public void Dispose()
    {
        foreach (var s in _subscriptions) s.Dispose();
    }

    private sealed class Subscription : IDisposable
    {
        private readonly InMemoryEventBus _bus;
        private readonly Func<HomeEvent, ValueTask> _handler;
        public readonly Channel<HomeEvent> Channel;
        public readonly string Name;
        public long Dropped;
        private Task? _reader;

        public Subscription(InMemoryEventBus bus, string name, Func<HomeEvent, ValueTask> handler, int capacity)
        {
            _bus = bus;
            Name = name;
            _handler = handler;
            Channel = System.Threading.Channels.Channel.CreateBounded<HomeEvent>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false,
            });
        }

        public void Start() => _reader = Task.Run(ReadLoop);

        private async Task ReadLoop()
        {
            await foreach (var evt in Channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    await _handler(evt).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A faulty subscriber must never take the bus down.
                    _bus._logger.LogError(ex, "Event subscriber {Subscriber} failed on {EventType}", Name, evt.GetType().Name);
                }
            }
        }

        public void Dispose()
        {
            _bus.Remove(this);
            Channel.Writer.TryComplete();
        }
    }
}
