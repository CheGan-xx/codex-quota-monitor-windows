using System.IO;
using System.Text.Json;

namespace CodexQuotaMonitor;

public sealed record ActivityStateSnapshot(
    CodexActivityState State,
    DateTimeOffset UpdatedAt,
    string? Message);

public static class ActivityStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CodexQuotaMonitor",
        "activity-state.json");

    public static string AuditLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CodexQuotaMonitor",
        "hook-events.log");

    public static string FallbackFilePath => Path.Combine(
        Path.GetTempPath(),
        "CodexQuotaMonitor",
        "activity-state.json");

    public static string FallbackAuditLogPath => Path.Combine(
        Path.GetTempPath(),
        "CodexQuotaMonitor",
        "hook-events.log");

    public static ActivityStateSnapshot Read()
    {
        var primary = TryRead(FilePath);
        var fallback = TryRead(FallbackFilePath);
        var useFallback = fallback.UpdatedAt > primary.UpdatedAt;
        var latest = useFallback ? fallback : primary;

        if (useFallback && fallback.UpdatedAt != DateTimeOffset.MinValue)
        {
            try
            {
                // Keep the relay file after promotion. Deleting it can race with a
                // newer Hook write and silently discard fast consecutive events.
                Write(fallback.State, fallback.Message);
            }
            catch
            {
                // The fallback remains readable even if promotion is temporarily blocked.
            }
        }

        var age = DateTimeOffset.Now - latest.UpdatedAt;
        if ((latest.State == CodexActivityState.Done && age > TimeSpan.FromMinutes(10)) ||
            (latest.State == CodexActivityState.Working && age > TimeSpan.FromHours(2)))
        {
            return new ActivityStateSnapshot(CodexActivityState.Idle, latest.UpdatedAt, null);
        }

        return latest;
    }

    public static void Write(CodexActivityState state, string? message = null)
    {
        WriteSnapshot(
            FilePath,
            new ActivityStateSnapshot(state, DateTimeOffset.Now, message));
        AppendAuditLog(AuditLogPath, state, message);
    }

    public static bool TryHandleCommandLine(string[] args)
    {
        if (!TryParseCommandLine(args, out var state, out var message))
        {
            return false;
        }

        var snapshot = new ActivityStateSnapshot(state, DateTimeOffset.Now, message);
        WriteSnapshot(FallbackFilePath, snapshot);
        AppendAuditLog(FallbackAuditLogPath, state, message);

        return true;
    }

    private static ActivityStateSnapshot TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return EmptySnapshot();
            }

            var persisted = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(path), JsonOptions);
            if (persisted is null || !Enum.TryParse<CodexActivityState>(persisted.State, ignoreCase: true, out var state))
            {
                return EmptySnapshot();
            }

            return new ActivityStateSnapshot(state, persisted.UpdatedAt, persisted.Message);
        }
        catch
        {
            return EmptySnapshot();
        }
    }

    private static ActivityStateSnapshot EmptySnapshot() =>
        new(CodexActivityState.Idle, DateTimeOffset.MinValue, null);

    private static void WriteSnapshot(string path, ActivityStateSnapshot snapshot)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var persisted = new PersistedState(snapshot.State.ToString(), snapshot.UpdatedAt, snapshot.Message);
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(persisted, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static void AppendAuditLog(string path, CodexActivityState state, string? message)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
            {
                File.Move(path, $"{path}.old", overwrite: true);
            }

            var safeMessage = string.IsNullOrWhiteSpace(message)
                ? "manual"
                : message.Replace('\r', ' ').Replace('\n', ' ');
            File.AppendAllText(
                path,
                $"{DateTimeOffset.Now:O}\t{safeMessage}\t{state}{Environment.NewLine}");
        }
        catch
        {
            // The state update is authoritative; diagnostic logging is best effort.
        }
    }

    private static bool TryParseCommandLine(
        string[] args,
        out CodexActivityState state,
        out string? message)
    {
        state = CodexActivityState.Idle;
        message = null;
        if (args.Length < 2 || !args[0].Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parsed = args[1].ToLowerInvariant() switch
        {
            "idle" => CodexActivityState.Idle,
            "working" => CodexActivityState.Working,
            "done" => CodexActivityState.Done,
            "waiting" => CodexActivityState.Waiting,
            "clear" => CodexActivityState.Idle,
            _ => (CodexActivityState?)null
        };

        if (parsed is null)
        {
            return false;
        }

        state = parsed.Value;
        message = args.Length > 2 ? string.Join(' ', args.Skip(2)) : null;
        return true;
    }

    private sealed record PersistedState(string State, DateTimeOffset UpdatedAt, string? Message);
}
