using System.Diagnostics;

namespace HomeAutomation.Tests.Infrastructure;

public static class Wait
{
    /// <summary>Polls a condition quickly (1 ms) so measured latencies stay meaningful.</summary>
    public static async Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null, string? because = null)
    {
        var sw = Stopwatch.StartNew();
        var limit = timeout ?? TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (sw.Elapsed > limit) throw new TimeoutException($"Condition not met within {limit.TotalSeconds}s: {because}");
            await Task.Delay(1);
        }
    }

    /// <summary>Polls an async condition (e.g. an HTTP call) every 20 ms.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null, string? because = null)
    {
        var sw = Stopwatch.StartNew();
        var limit = timeout ?? TimeSpan.FromSeconds(10);
        while (!await condition())
        {
            if (sw.Elapsed > limit) throw new TimeoutException($"Condition not met within {limit.TotalSeconds}s: {because}");
            await Task.Delay(20);
        }
    }
}
