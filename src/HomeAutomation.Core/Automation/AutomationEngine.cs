using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;
using HomeAutomation.Core.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeAutomation.Core.Automation;

/// <summary>
/// Event-driven rule engine. Rules are indexed by trigger device so each state change only
/// evaluates the rules that could care about it. Triggers are edge-triggered: a rule fires when
/// its trigger goes from not-matching to matching, never repeatedly while it stays matched.
/// Schedule triggers (time of day, sunrise/sunset) are evaluated by <see cref="RunSchedule"/>, once per minute.
/// Actions run off the event bus on one ordered queue per target device, so commands to the same device keep the
/// order in which their rules fired (motion on, then off) while a slow device never stalls the others.
/// </summary>
public sealed class AutomationEngine : IDisposable
{
    /// <summary>Default per-rule fuse: a rule that runs more often than this per minute is skipped until it calms down.</summary>
    public const int DefaultMaxRunsPerMinute = 30;
    /// <summary>Longest allowed delay or cooldown (24 h).</summary>
    public const int MaxDelayMs = 24 * 60 * 60 * 1000;

    private readonly HomeEngine _engine;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly int _maxRunsPerMinute;
    private readonly IDisposable _subscription;
    private readonly Lock _gate = new();
    private volatile Dictionary<string, AutomationRule[]> _byDevice = new();
    private readonly ConcurrentDictionary<string, AutomationRule> _rules = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RuleState> _state = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Channel<QueuedAction>> _queues = new(StringComparer.Ordinal);
    private readonly List<Task> _workers = [];
    private readonly CancellationTokenSource _stopping = new();
    private int _disposed;

    public AutomationEngine(HomeEngine engine, ILogger<AutomationEngine>? logger = null, TimeProvider? time = null,
        int maxRunsPerMinute = DefaultMaxRunsPerMinute)
    {
        _engine = engine;
        _logger = logger ?? NullLogger<AutomationEngine>.Instance;
        _time = time ?? TimeProvider.System;
        _maxRunsPerMinute = maxRunsPerMinute;
        _subscription = engine.Bus.Subscribe("automations", OnEvent);
    }

    public IReadOnlyCollection<AutomationRule> Rules => _rules.Values.OrderBy(r => r.Id).ToArray();

    /// <summary>When the rule last ran (since the hub started), or null.</summary>
    public DateTimeOffset? LastRunAt(string id)
    {
        if (!_state.TryGetValue(id, out var st)) return null;
        lock (st) return st.LastRun;
    }

    public AutomationRule? Get(string id) => _rules.GetValueOrDefault(id);

    public void Upsert(AutomationRule rule)
    {
        lock (_gate)
        {
            var previous = _rules.GetValueOrDefault(rule.Id);
            _rules[rule.Id] = rule;
            // Renaming or pausing a rule keeps its state, including delayed actions already on their way
            // (a paused "lights off in 10 minutes" still turns the lights off).
            if (previous is not null && SameBehaviour(previous, rule) && _state.ContainsKey(rule.Id))
            {
                Reindex();
                return;
            }
            var fresh = new RuleState { LastMatch = Baseline(rule) };
            if (_state.TryGetValue(rule.Id, out var old))
            {
                old.Cts.Cancel(); // pending delayed actions belong to the old version of the rule
                lock (old) { fresh.LastRun = old.LastRun; fresh.Runs = old.Runs; }
            }
            _state[rule.Id] = fresh;
            Reindex();
        }
    }

    /// <summary>True when the two versions of a rule differ at most in name and enabled flag.</summary>
    public static bool SameBehaviour(AutomationRule a, AutomationRule b)
        => JsonSerializer.Serialize(a with { Name = "", Enabled = true }) == JsonSerializer.Serialize(b with { Name = "", Enabled = true });

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var removed = _rules.TryRemove(id, out _);
            if (_state.TryRemove(id, out var st)) st.Cts.Cancel();
            Reindex();
            return removed;
        }
    }

    public void Load(IEnumerable<AutomationRule> rules)
    {
        lock (_gate)
        {
            foreach (var st in _state.Values) st.Cts.Cancel();
            _state.Clear();
            _rules.Clear();
            foreach (var r in rules)
            {
                _rules[r.Id] = r;
                _state[r.Id] = new RuleState { LastMatch = Baseline(r) };
            }
            Reindex();
        }
    }

    /// <summary>
    /// The trigger's current match state, or null when the capability has no value yet. A null baseline means the
    /// next value only establishes the baseline: after a restart, retained MQTT states arrive as "changes", and
    /// they must not fire every matching rule.
    /// </summary>
    private bool? Baseline(AutomationRule rule)
        => !rule.Trigger.IsSchedule && _engine.Registry.Get(rule.Trigger.DeviceId) is { } snap && snap.State.TryGetValue(rule.Trigger.CapabilityId, out var v)
            ? Matches(rule.Trigger, v)
            : null;

    private void Reindex()
        => _byDevice = _rules.Values.Where(r => !r.Trigger.IsSchedule)
            .GroupBy(r => r.Trigger.DeviceId).ToDictionary(g => g.Key, g => g.ToArray());

    private ValueTask OnEvent(HomeEvent evt)
    {
        if (evt is not StateChangedEvent sc || !_byDevice.TryGetValue(sc.DeviceId, out var rules)) return ValueTask.CompletedTask;
        foreach (var rule in rules)
        {
            if (!rule.Enabled || !sc.Changes.TryGetValue(rule.Trigger.CapabilityId, out var value)) continue;
            if (!_state.TryGetValue(rule.Id, out var st)) continue;
            var matches = Matches(rule.Trigger, value);
            bool? was;
            lock (st) { was = st.LastMatch; st.LastMatch = matches; }
            if (was is null || was.Value || !matches) continue; // first sighting only sets the baseline; edge-triggered
            if (!ConditionsHold(rule)) continue;
            TryFire(rule, st, sc.DeviceId);
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Trigger device id reported for rules fired by their schedule.</summary>
    public const string ScheduleTriggerId = "schedule";

    /// <summary>
    /// Fires the enabled schedule rules due in the minute containing <paramref name="utcNow"/>. Each rule fires at
    /// most once per local minute (a repeated call, or the repeated hour when clocks go back, does nothing).
    /// Returns the number of rules fired.
    /// </summary>
    public int RunSchedule(DateTimeOffset utcNow, ScheduleContext context)
    {
        var minute = new DateTimeOffset(utcNow.UtcTicks - utcNow.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var local = TimeZoneInfo.ConvertTime(minute, context.Zone);
        var localKey = local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var fired = 0;
        foreach (var rule in _rules.Values)
        {
            if (!rule.Enabled || !rule.Trigger.IsSchedule || !_state.TryGetValue(rule.Id, out var st)) continue;
            if (!IsDue(rule.Trigger, minute, local, context)) continue;
            lock (st)
            {
                if (st.LastScheduledMinute == localKey) continue;
                st.LastScheduledMinute = localKey;
            }
            if (!ConditionsHold(rule)) continue;
            if (TryFire(rule, st, ScheduleTriggerId)) fired++;
        }
        return fired;
    }

    /// <summary>True when a schedule trigger is due in the given minute.</summary>
    public static bool IsDue(StateMatch trigger, DateTimeOffset minuteUtc, DateTimeOffset local, ScheduleContext context)
    {
        if (trigger.Days is { Count: > 0 } days && !days.Contains((int)local.DayOfWeek)) return false;
        if (trigger.Time is { } time)
            return TryParseTime(time, out var t) && t.Hour == local.Hour && t.Minute == local.Minute;
        if (trigger.Sun is not { } sun || context.Latitude is not { } lat || context.Longitude is not { } lon) return false;
        var sunrise = string.Equals(sun, "sunrise", StringComparison.OrdinalIgnoreCase);
        var offset = TimeSpan.FromMinutes(trigger.OffsetMinutes ?? 0);
        var today = DateOnly.FromDateTime(local.DateTime);
        // The sun event (plus offset) may fall on the UTC day before or after the local day: check the neighbours too.
        for (var d = -1; d <= 1; d++)
        {
            if (SunTimes.Compute(today.AddDays(d), lat, lon, sunrise) is not { } at) continue;
            var due = at + offset;
            if (due.UtcTicks - due.UtcTicks % TimeSpan.TicksPerMinute == minuteUtc.UtcTicks) return true;
        }
        return false;
    }

    public static bool TryParseTime(string? s, out TimeOnly time)
        => TimeOnly.TryParseExact(s, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>Applies cooldown and the loop fuse, then starts the rule's actions. Returns false when skipped.</summary>
    private bool TryFire(AutomationRule rule, RuleState st, string triggerDeviceId)
    {
        var now = _time.GetUtcNow();
        lock (st)
        {
            if (rule.CooldownMs > 0 && st.LastRun is { } last && (now - last).TotalMilliseconds < rule.CooldownMs)
                return false;
            while (st.Runs.Count > 0 && now - st.Runs.Peek() >= TimeSpan.FromMinutes(1)) st.Runs.Dequeue();
            if (st.Runs.Count >= _maxRunsPerMinute)
            {
                if (st.FuseWarnedAt is not { } warned || now - warned >= TimeSpan.FromMinutes(1))
                {
                    st.FuseWarnedAt = now;
                    _logger.LogWarning("Automation {Rule} ran {Count} times in the last minute; skipping runs until it calms down (possible loop)",
                        rule.Id, st.Runs.Count);
                }
                return false;
            }
            st.Runs.Enqueue(now);
            st.LastRun = now;
        }
        _engine.Bus.Publish(new AutomationTriggeredEvent(rule.Id, triggerDeviceId));
        var token = st.Token;
        foreach (var action in rule.Actions)
        {
            if (action.DelayMs > 0) _ = RunDelayedAsync(rule, action, token);
            else Enqueue(rule, action, token);
        }
        return true;
    }

    private async Task RunDelayedAsync(AutomationRule rule, AutomationAction action, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(action.DelayMs), _time, ct).ConfigureAwait(false);
            Enqueue(rule, action, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Queues an action on its device's ordered queue; one worker per device runs them one after another.</summary>
    private void Enqueue(AutomationRule rule, AutomationAction action, CancellationToken ct)
    {
        Channel<QueuedAction> queue;
        lock (_queues)
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            if (!_queues.TryGetValue(action.DeviceId, out queue!))
            {
                queue = Channel.CreateUnbounded<QueuedAction>(new UnboundedChannelOptions { SingleReader = true });
                _queues[action.DeviceId] = queue;
                var reader = queue.Reader;
                _workers.Add(Task.Run(() => WorkerAsync(reader)));
            }
        }
        queue.Writer.TryWrite(new QueuedAction(rule, action, ct));
    }

    private async Task WorkerAsync(ChannelReader<QueuedAction> reader)
    {
        try
        {
            await foreach (var item in reader.ReadAllAsync(_stopping.Token).ConfigureAwait(false))
            {
                if (item.Token.IsCancellationRequested) continue;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(item.Token, _stopping.Token);
                try
                {
                    await RunAction(item.Rule, item.Action, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Automation {Rule} failed", item.Rule.Id);
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    private async Task RunAction(AutomationRule rule, AutomationAction action, CancellationToken ct)
    {
        var result = await _engine.ExecuteAsync(new DeviceCommand(action.DeviceId, action.CapabilityId, action.Value), $"automation:{rule.Id}", ct)
            .ConfigureAwait(false);
        if (!result.Success)
            _logger.LogWarning("Automation {Rule} action on {Device}/{Cap} failed: {Error}", rule.Id, action.DeviceId, action.CapabilityId, result.Error);
    }

    private bool ConditionsHold(AutomationRule rule)
    {
        foreach (var c in rule.Conditions)
        {
            var snap = _engine.Registry.Get(c.DeviceId);
            if (snap is null || !snap.State.TryGetValue(c.CapabilityId, out var v) || !Matches(c, v)) return false;
        }
        return true;
    }

    public static bool Matches(StateMatch match, object? value)
    {
        if (match.EqualTo is { } eq)
        {
            return eq.ValueKind switch
            {
                JsonValueKind.True => value is true,
                JsonValueKind.False => value is false,
                JsonValueKind.Number => AsDouble(value) is { } d && Math.Abs(d - eq.GetDouble()) < 1e-9,
                JsonValueKind.String => string.Equals(value?.ToString(), eq.GetString(), StringComparison.OrdinalIgnoreCase),
                JsonValueKind.Null => value is null,
                _ => false,
            };
        }
        var num = AsDouble(value);
        if (num is null) return false;
        if (match.Above is { } above && !(num > above)) return false;
        if (match.Below is { } below && !(num < below)) return false;
        return match.Above is not null || match.Below is not null;
    }

    private static double? AsDouble(object? v) => v switch
    {
        double d => d,
        int i => i,
        long l => l,
        bool b => b ? 1 : 0,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };

    /// <summary>Stops the engine: no new runs, pending delayed actions are cancelled, the device workers stop.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _subscription.Dispose();
        lock (_gate)
        {
            foreach (var st in _state.Values) st.Cts.Cancel();
            _state.Clear();
        }
        Task[] workers;
        lock (_queues)
        {
            foreach (var q in _queues.Values) q.Writer.TryComplete();
            workers = _workers.ToArray();
        }
        _stopping.Cancel();
        try { Task.WaitAll(workers, TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
    }

    private sealed record QueuedAction(AutomationRule Rule, AutomationAction Action, CancellationToken Token);

    private sealed class RuleState
    {
        public readonly CancellationTokenSource Cts = new();
        public bool? LastMatch;
        public DateTimeOffset? LastRun;
        public DateTimeOffset? FuseWarnedAt;
        /// <summary>Local "yyyy-MM-dd HH:mm" of the last schedule match, so a minute never fires twice.</summary>
        public string? LastScheduledMinute;
        public Queue<DateTimeOffset> Runs = new();

        /// <summary>Token for this rule version's actions; cancelled when the rule is replaced or removed.</summary>
        public CancellationToken Token => Cts.Token;
    }
}
