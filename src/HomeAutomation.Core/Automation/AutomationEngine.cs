using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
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

    public void Upsert(AutomationRule rule)
    {
        lock (_gate)
        {
            _rules[rule.Id] = rule;
            var fresh = new RuleState { LastMatch = Baseline(rule) };
            if (_state.TryGetValue(rule.Id, out var old))
            {
                old.Cts.Cancel(); // pending delayed actions belong to the old version of the rule
                lock (old) { fresh.LastRun = old.LastRun; fresh.Runs = old.Runs; }
                old.Cts.Dispose();
            }
            _state[rule.Id] = fresh;
            Reindex();
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var removed = _rules.TryRemove(id, out _);
            if (_state.TryRemove(id, out var st)) { st.Cts.Cancel(); st.Cts.Dispose(); }
            Reindex();
            return removed;
        }
    }

    public void Load(IEnumerable<AutomationRule> rules)
    {
        lock (_gate)
        {
            foreach (var st in _state.Values) { st.Cts.Cancel(); st.Cts.Dispose(); }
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
        => _engine.Registry.Get(rule.Trigger.DeviceId) is { } snap && snap.State.TryGetValue(rule.Trigger.CapabilityId, out var v)
            ? Matches(rule.Trigger, v)
            : null;

    private void Reindex()
        => _byDevice = _rules.Values.GroupBy(r => r.Trigger.DeviceId).ToDictionary(g => g.Key, g => g.ToArray());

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
            var now = _time.GetUtcNow();
            lock (st)
            {
                if (rule.CooldownMs > 0 && st.LastRun is { } last && (now - last).TotalMilliseconds < rule.CooldownMs)
                    continue;
                while (st.Runs.Count > 0 && now - st.Runs.Peek() >= TimeSpan.FromMinutes(1)) st.Runs.Dequeue();
                if (st.Runs.Count >= _maxRunsPerMinute)
                {
                    if (st.FuseWarnedAt is not { } warned || now - warned >= TimeSpan.FromMinutes(1))
                    {
                        st.FuseWarnedAt = now;
                        _logger.LogWarning("Automation {Rule} ran {Count} times in the last minute; skipping runs until it calms down (possible loop)",
                            rule.Id, st.Runs.Count);
                    }
                    continue;
                }
                st.Runs.Enqueue(now);
                st.LastRun = now;
            }
            _engine.Bus.Publish(new AutomationTriggeredEvent(rule.Id, sc.DeviceId));
            var token = st.Token;
            // Off the evaluation path: a slow or offline device must not stall rule evaluation for everyone else.
            _ = Task.Run(() => RunActionsAsync(rule, token));
        }
        return ValueTask.CompletedTask;
    }

    private async Task RunActionsAsync(AutomationRule rule, CancellationToken ct)
    {
        try
        {
            foreach (var action in rule.Actions)
            {
                if (ct.IsCancellationRequested) return;
                if (action.DelayMs > 0)
                    _ = RunDelayedAsync(rule, action, ct);
                else
                    await RunAction(rule, action, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Automation {Rule} failed", rule.Id);
        }
    }

    private async Task RunDelayedAsync(AutomationRule rule, AutomationAction action, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(action.DelayMs), _time, ct).ConfigureAwait(false);
            await RunAction(rule, action, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delayed action of automation {Rule} failed", rule.Id);
        }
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _subscription.Dispose();
        lock (_gate)
        {
            foreach (var st in _state.Values) { st.Cts.Cancel(); st.Cts.Dispose(); }
            _state.Clear();
        }
    }

    private sealed class RuleState
    {
        public readonly CancellationTokenSource Cts = new();
        public bool? LastMatch;
        public DateTimeOffset? LastRun;
        public DateTimeOffset? FuseWarnedAt;
        public Queue<DateTimeOffset> Runs = new();

        /// <summary>Token for this rule version's actions; already cancelled if the rule was replaced meanwhile.</summary>
        public CancellationToken Token
        {
            get
            {
                try { return Cts.Token; }
                catch (ObjectDisposedException) { return new CancellationToken(canceled: true); }
            }
        }
    }
}
