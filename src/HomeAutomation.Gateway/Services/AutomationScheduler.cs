using HomeAutomation.Core.Automation;

namespace HomeAutomation.Gateway.Services;

/// <summary>
/// Minute clock for schedule triggers: wakes just after each minute boundary and lets the automation engine fire the
/// rules due in that minute, in the home's time zone. The minute in which the hub starts is never evaluated, so a
/// restart can't fire a rule twice in the same minute, and missed minutes (downtime, a sleeping host) are not caught up.
/// </summary>
public sealed class AutomationScheduler(
    AutomationEngine automations,
    HomeConfigStore home,
    TimeProvider time,
    ILogger<AutomationScheduler> logger) : BackgroundService
{
    /// <summary>Fires slightly after the boundary so a timer that runs a little early still lands in the new minute.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(50);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var last = MinuteOf(time.GetUtcNow());
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = time.GetUtcNow();
            var next = last.AddMinutes(1);
            if (next > now)
            {
                try { await Task.Delay(next - now + Slack, time, stoppingToken); }
                catch (OperationCanceledException) { return; }
                now = time.GetUtcNow();
            }
            var minute = MinuteOf(now);
            if (minute <= last) continue; // woke early
            last = minute; // only the current minute: no catch-up after a long sleep
            try
            {
                var fired = automations.RunSchedule(minute, Context(home.Current.Settings));
                if (fired > 0) logger.LogInformation("Schedule fired {Count} automation(s) at {Minute:HH:mm} UTC", fired, minute);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Evaluating schedules failed");
            }
        }
    }

    public static DateTimeOffset MinuteOf(DateTimeOffset t) => new(t.UtcTicks - t.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);

    public static ScheduleContext Context(HomeSettings settings)
        => new(TimeZoneInfo.TryFindSystemTimeZoneById(settings.TimeZone, out var zone) ? zone : TimeZoneInfo.Utc,
            settings.Latitude, settings.Longitude);
}
