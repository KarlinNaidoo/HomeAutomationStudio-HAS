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
    private readonly HomeEngine _engine;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly IDisposable _subscription;
    private volatile Dictionary<string, AutomationRule[]> _byDevice = new();
    private readonly ConcurrentDictionary<string, AutomationRule> _rules = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _lastMatch = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRun = new(StringComparer.Ordinal);

    public AutomationEngine(HomeEngine engine, ILogger<AutomationEngine>? logger = null, TimeProvider? time = null)
    {
        _engine = engine;
        _logger = logger ?? NullLogger<AutomationEngine>.Instance;
        _time = time ?? TimeProvider.System;
        _subscription = engine.Bus.Subscribe("automations", OnEvent);
    }

    public IReadOnlyCollection<AutomationRule> Rules => _rules.Values.OrderBy(r => r.Id).ToArray();

    public void Upsert(AutomationRule rule)
    {
        _rules[rule.Id] = rule;
        _lastMatch.TryRemove(rule.Id, out _);
        Reindex();
    }

    public bool Remove(string id)
    {
        var removed = _rules.TryRemove(id, out _);
        Reindex();
        return removed;
    }

    public void Load(IEnumerable<AutomationRule> rules)
    {
        _rules.Clear();
        foreach (var r in rules) _rules[r.Id] = r;
        Reindex();
    }

    private void Reindex()
        => _byDevice = _rules.Values.GroupBy(r => r.Trigger.DeviceId).ToDictionary(g => g.Key, g => g.ToArray());

    private async ValueTask OnEvent(HomeEvent evt)
    {
        if (evt is not StateChangedEvent sc || !_byDevice.TryGetValue(sc.DeviceId, out var rules)) return;
        foreach (var rule in rules)
        {
            if (!rule.Enabled || !sc.Changes.TryGetValue(rule.Trigger.CapabilityId, out var value)) continue;
            var matches = Matches(rule.Trigger, value);
            var was = _lastMatch.TryGetValue(rule.Id, out var w) && w;
            _lastMatch[rule.Id] = matches;
            if (!matches || was) continue;
            if (!ConditionsHold(rule)) continue;
            var now = _time.GetUtcNow();
            if (rule.CooldownMs > 0 && _lastRun.TryGetValue(rule.Id, out var last) && (now - last).TotalMilliseconds < rule.CooldownMs)
                continue;
            _lastRun[rule.Id] = now;
            _engine.Bus.Publish(new AutomationTriggeredEvent(rule.Id, sc.DeviceId));
            await RunActionsAsync(rule).ConfigureAwait(false);
        }
    }

    private async Task RunActionsAsync(AutomationRule rule)
    {
        // Immediate actions run inline for minimum latency; delayed ones are scheduled without blocking the bus.
        foreach (var action in rule.Actions)
        {
            if (action.DelayMs > 0)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(action.DelayMs), _time).ConfigureAwait(false);
                    await RunAction(rule, action).ConfigureAwait(false);
                });
            }
            else
            {
                await RunAction(rule, action).ConfigureAwait(false);
            }
        }
    }

    private async Task RunAction(AutomationRule rule, AutomationAction action)
    {
        var result = await _engine.ExecuteAsync(new DeviceCommand(action.DeviceId, action.CapabilityId, action.Value), $"automation:{rule.Id}")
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

    public void Dispose() => _subscription.Dispose();
}
