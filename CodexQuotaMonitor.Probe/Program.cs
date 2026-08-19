using CodexQuotaMonitor;
using System.Diagnostics;

if (args.Contains("--local-only", StringComparer.OrdinalIgnoreCase))
{
    var reader = new LocalTokenUsageReader();
    reader.Diagnostic += message => Console.Error.WriteLine($"local diagnostic: {message}");
    var stopwatch = Stopwatch.StartNew();
    var first = await reader.ReadAsync(CancellationToken.None);
    var firstMilliseconds = stopwatch.ElapsedMilliseconds;
    stopwatch.Restart();
    var cached = await reader.ReadAsync(CancellationToken.None);
    Console.WriteLine($"local token usage: today={first.TodayTokens} lifetime={first.LifetimeTokens} sessions={first.SessionCount}");
    var stable = first.TodayTokens == cached.TodayTokens &&
                 first.LifetimeTokens == cached.LifetimeTokens &&
                 first.SessionCount == cached.SessionCount;
    Console.WriteLine($"timing: first={firstMilliseconds}ms cached={stopwatch.ElapsedMilliseconds}ms stable={stable}");
    return;
}

try
{
    using var client = new CodexAppServerClient();
    client.Diagnostic += message => Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
    var snapshot = await client.GetRateLimitsAsync(CancellationToken.None);
    Console.WriteLine(snapshot.FiveHour is null
        ? "5h unavailable"
        : $"5h remaining={snapshot.FiveHour.RemainingPercent:0.##}% reset={snapshot.FiveHour.ResetsAt:O}");
    Console.WriteLine(snapshot.Weekly is null
        ? "week unavailable"
        : $"week remaining={snapshot.Weekly.RemainingPercent:0.##}% reset={snapshot.Weekly.ResetsAt:O}");

    var refreshed = await client.GetRateLimitsAsync(CancellationToken.None);
    Console.WriteLine(refreshed.Weekly is null
        ? "second refresh: week unavailable"
        : $"second refresh: week remaining={refreshed.Weekly.RemainingPercent:0.##}%");

    var localUsage = await new LocalTokenUsageReader().ReadAsync(CancellationToken.None);
    Console.WriteLine($"local token usage: today={localUsage.TodayTokens} lifetime={localUsage.LifetimeTokens} sessions={localUsage.SessionCount}");

    var accountUsage = await client.GetTokenUsageAsync(CancellationToken.None);
    Console.WriteLine($"account token usage (may lag): today={accountUsage.TodayTokens?.ToString() ?? "n/a"} lifetime={accountUsage.LifetimeTokens?.ToString() ?? "n/a"}");
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.ToString());
    Environment.ExitCode = 1;
}
