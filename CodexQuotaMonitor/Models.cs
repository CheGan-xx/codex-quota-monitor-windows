namespace CodexQuotaMonitor;

public sealed record RateLimitWindow(
    string Label,
    double RemainingPercent,
    double UsedPercent,
    DateTimeOffset? ResetsAt,
    long? WindowDurationMinutes);

public sealed record RateLimitsSnapshot(
    RateLimitWindow? FiveHour,
    RateLimitWindow? Weekly,
    DateTimeOffset RetrievedAt);

public sealed record TokenUsageSnapshot(
    long? TodayTokens,
    long? LifetimeTokens,
    DateTimeOffset RetrievedAt,
    bool IsRealtimeLocal = false,
    int SessionCount = 0);

public enum CodexActivityState
{
    Idle,
    Working,
    Done,
    Waiting
}
