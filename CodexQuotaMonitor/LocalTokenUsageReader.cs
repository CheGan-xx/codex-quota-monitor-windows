using System.Globalization;
using System.IO;
using System.Text.Json;

namespace CodexQuotaMonitor;

/// <summary>
/// Reads the cumulative token counters that Codex persists in local rollout files.
/// Unlike account/usage/read, these counters update as each model response completes.
/// </summary>
public sealed class LocalTokenUsageReader
{
    private readonly Dictionary<string, CachedFileUsage> _cache = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly _cacheDate;

    public event Action<string>? Diagnostic;

    public Task<TokenUsageSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Read(cancellationToken), cancellationToken);

    private TokenUsageSnapshot Read(CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_cacheDate != today)
        {
            _cache.Clear();
            _cacheDate = today;
        }

        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".codex");
        }

        var roots = new[]
        {
            Path.Combine(codexHome, "sessions"),
            Path.Combine(codexHome, "archived_sessions")
        };
        var files = roots
            .Where(Directory.Exists)
            .SelectMany(root => EnumerateSessionFiles(root))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var existingFiles = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        foreach (var stalePath in _cache.Keys.Where(path => !existingFiles.Contains(path)).ToArray())
        {
            _cache.Remove(stalePath);
        }

        long todayTokens = 0;
        long lifetimeTokens = 0;
        var sessionCount = 0;

        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CachedFileUsage usage;
            try
            {
                var file = new FileInfo(path);
                if (_cache.TryGetValue(path, out var cached) &&
                    cached.Length == file.Length &&
                    cached.LastWriteTimeUtc == file.LastWriteTimeUtc)
                {
                    usage = cached;
                }
                else
                {
                    usage = ParseFile(path, file.Length, file.LastWriteTimeUtc, today, cancellationToken);
                    _cache[path] = usage;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (!_cache.TryGetValue(path, out var fallbackUsage))
                {
                    Diagnostic?.Invoke($"unreadable session: {path} ({exception.Message})");
                    continue;
                }

                usage = fallbackUsage;
            }

            if (usage.LifetimeTokens <= 0)
            {
                if (usage.MatchedEvents > 0)
                {
                    Diagnostic?.Invoke($"unrecognized token_count schema: {path}");
                }
                continue;
            }

            todayTokens += usage.TodayTokens;
            lifetimeTokens += usage.LifetimeTokens;
            sessionCount++;
        }

        return new TokenUsageSnapshot(
            todayTokens,
            lifetimeTokens,
            DateTimeOffset.Now,
            IsRealtimeLocal: true,
            SessionCount: sessionCount);
    }

    private static CachedFileUsage ParseFile(
        string path,
        long length,
        DateTime lastWriteTimeUtc,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        long previousTotal = 0;
        long latestTotal = 0;
        long todayTokens = 0;
        var lineNumber = 0;
        var matchedEvents = 0;
        var parsedEvents = 0;

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);
        using var reader = new StreamReader(stream);

        while (reader.ReadLine() is { } line)
        {
            if ((++lineNumber & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!line.Contains("\"type\":\"token_count\"", StringComparison.Ordinal))
            {
                continue;
            }

            matchedEvents++;

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("timestamp", out var timestampElement) ||
                    timestampElement.ValueKind != JsonValueKind.String ||
                    !DateTimeOffset.TryParse(
                        timestampElement.GetString(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal,
                        out var timestamp) ||
                    !TryReadTotalTokens(root, out var totalTokens))
                {
                    continue;
                }

                var delta = totalTokens - previousTotal;
                if (DateOnly.FromDateTime(timestamp.LocalDateTime) == today && delta > 0)
                {
                    todayTokens += delta;
                }

                previousTotal = totalTokens;
                latestTotal = totalTokens;
                parsedEvents++;
            }
            catch (JsonException)
            {
                // A concurrently written final line can be incomplete. It will be
                // reconsidered on the next refresh when the file length changes.
            }
        }

        return new CachedFileUsage(
            length,
            lastWriteTimeUtc,
            todayTokens,
            latestTotal,
            matchedEvents,
            parsedEvents);
    }

    private static bool TryReadTotalTokens(JsonElement root, out long totalTokens)
    {
        totalTokens = 0;
        return root.ValueKind == JsonValueKind.Object &&
               root.TryGetProperty("payload", out var payload) &&
               payload.ValueKind == JsonValueKind.Object &&
               payload.TryGetProperty("info", out var info) &&
               info.ValueKind == JsonValueKind.Object &&
               info.TryGetProperty("total_token_usage", out var totalUsage) &&
               totalUsage.ValueKind == JsonValueKind.Object &&
               totalUsage.TryGetProperty("total_tokens", out var total) &&
               total.TryGetInt64(out totalTokens);
    }

    private static IEnumerable<string> EnumerateSessionFiles(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories).ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private sealed record CachedFileUsage(
        long Length,
        DateTime LastWriteTimeUtc,
        long TodayTokens,
        long LifetimeTokens,
        int MatchedEvents,
        int ParsedEvents);
}
