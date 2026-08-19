using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace CodexQuotaMonitor;

/// <summary>
/// Persistent JSON-RPC client for the local Codex app-server. It never reads auth.json:
/// the server uses the signed-in Codex desktop/CLI session itself.
/// </summary>
public sealed class CodexAppServerClient : IDisposable
{
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private Process? _process;
    private int _nextRequestId;
    private string? _lastStandardError;
    private bool _disposed;

    public event Action<string>? Diagnostic;

    public Task<RateLimitsSnapshot> GetRateLimitsAsync(CancellationToken cancellationToken) =>
        ExecuteWithRetryAsync(GetRateLimitsOnceAsync, cancellationToken);

    private async Task<RateLimitsSnapshot> GetRateLimitsOnceAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _requestGate.WaitAsync(cancellationToken);
        var stage = "初始化";

        try
        {
            try
            {
                using var initializeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                initializeTimeout.CancelAfter(InitializeTimeout);
                await EnsureConnectedAsync(initializeTimeout.Token);

                stage = "读取额度";
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestTimeout.CancelAfter(RequestTimeout);
                var token = requestTimeout.Token;
                var requestId = ++_nextRequestId;
                await SendAsync(new { id = requestId, method = "account/rateLimits/read" }, token);
                using var response = await ReadResponseAsync(requestId, token);

                if (response.RootElement.TryGetProperty("error", out var error))
                {
                    throw new InvalidOperationException(GetErrorMessage(error));
                }

                var rateLimits = FindRateLimits(response.RootElement)
                    ?? throw new InvalidOperationException("Codex app-server 未返回额度数据。请确认已登录 Codex。");
                return ParseSnapshot(rateLimits);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                ResetServer();
                throw new TimeoutException($"Codex app-server {stage}超时；下次刷新会自动重连。");
            }
            catch
            {
                ResetServer();
                throw;
            }
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public Task<TokenUsageSnapshot> GetTokenUsageAsync(CancellationToken cancellationToken) =>
        ExecuteWithRetryAsync(GetTokenUsageOnceAsync, cancellationToken);

    private async Task<TokenUsageSnapshot> GetTokenUsageOnceAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _requestGate.WaitAsync(cancellationToken);
        var stage = "初始化";

        try
        {
            try
            {
                using var initializeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                initializeTimeout.CancelAfter(InitializeTimeout);
                await EnsureConnectedAsync(initializeTimeout.Token);

                stage = "读取 token 用量";
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestTimeout.CancelAfter(RequestTimeout);
                var token = requestTimeout.Token;
                var requestId = ++_nextRequestId;
                await SendAsync(new { id = requestId, method = "account/usage/read" }, token);
                using var response = await ReadResponseAsync(requestId, token);

                if (response.RootElement.TryGetProperty("error", out var error))
                {
                    throw new InvalidOperationException(GetErrorMessage(error));
                }

                var result = response.RootElement.TryGetProperty("result", out var resultElement)
                    ? resultElement
                    : response.RootElement;
                return ParseTokenUsage(result);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                ResetServer();
                throw new TimeoutException($"Codex app-server {stage}超时；下次刷新会自动重连。");
            }
            catch
            {
                ResetServer();
                throw;
            }
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ResetServer();
    }

    private async Task EnsureConnectedAsync(CancellationToken token)
    {
        if (_process is { HasExited: false })
        {
            return;
        }

        ResetServer();
        _process = StartServer();
        Diagnostic?.Invoke($"started pid={_process.Id}");
        _process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                _lastStandardError = args.Data;
                Diagnostic?.Invoke($"stderr: {args.Data}");
            }
        };
        _process.BeginErrorReadLine();

        var initializeId = ++_nextRequestId;
        var clientVersion = typeof(CodexAppServerClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        await SendAsync(new
        {
            id = initializeId,
            method = "initialize",
            @params = new
            {
                clientInfo = new { name = "CodexQuotaMonitor", version = clientVersion },
                capabilities = new { experimentalApi = false }
            }
        }, token);
        using var initializeResponse = await ReadResponseAsync(initializeId, token);

        if (initializeResponse.RootElement.TryGetProperty("error", out var error))
        {
            throw new InvalidOperationException(GetErrorMessage(error));
        }

        await SendAsync(new { method = "initialized" }, token);
    }

    private static Process StartServer()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ResolveCodexExecutable(),
            Arguments = "app-server --stdio",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };

        try
        {
            return Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动 Codex app-server。");
        }
        catch (Exception exception) when (exception is Win32Exception or FileNotFoundException)
        {
            throw new InvalidOperationException(
                "找不到可独立运行的 Codex CLI。请安装 @openai/codex，或设置 CODEX_EXECUTABLE 指向 codex.exe。",
                exception);
        }
    }

    private static string ResolveCodexExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("CODEX_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!File.Exists(configured))
            {
                throw new InvalidOperationException("CODEX_EXECUTABLE 指向的文件不存在。");
            }

            return configured;
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? (Package: "codex-win32-arm64", Vendor: "aarch64-pc-windows-msvc")
            : (Package: "codex-win32-x64", Vendor: "x86_64-pc-windows-msvc");
        var npmCodex = Path.Combine(
            appData,
            "npm",
            "node_modules",
            "@openai",
            "codex",
            "node_modules",
            "@openai",
            architecture.Package,
            "vendor",
            architecture.Vendor,
            "bin",
            "codex.exe");
        if (File.Exists(npmCodex))
        {
            return npmCodex;
        }

        return "codex";
    }

    private async Task SendAsync(object payload, CancellationToken token)
    {
        if (_process is null)
        {
            throw new InvalidOperationException("Codex app-server 尚未启动。");
        }

        var json = JsonSerializer.Serialize(payload);
        Diagnostic?.Invoke($"> {json}");
        await _process.StandardInput.WriteLineAsync(json.AsMemory(), token);
        await _process.StandardInput.FlushAsync(token);
    }

    private async Task<JsonDocument> ReadResponseAsync(int requestId, CancellationToken token)
    {
        if (_process is null)
        {
            throw new InvalidOperationException("Codex app-server 尚未启动。");
        }

        while (true)
        {
            var line = await _process.StandardOutput.ReadLineAsync(token);
            if (line is null)
            {
                var detail = string.IsNullOrWhiteSpace(_lastStandardError) ? string.Empty : $"：{_lastStandardError}";
                throw new InvalidOperationException($"Codex app-server 在返回数据前已退出{detail}");
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            Diagnostic?.Invoke($"< {line}");

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            if (document.RootElement.TryGetProperty("id", out var id) && IdMatches(id, requestId))
            {
                return document;
            }

            document.Dispose();
        }
    }

    private void ResetServer()
    {
        var process = _process;
        _process = null;
        _lastStandardError = null;

        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    private static RateLimitsSnapshot ParseSnapshot(JsonElement rateLimits)
    {
        var primary = ParseWindow(rateLimits, "primary");
        var secondary = ParseWindow(rateLimits, "secondary");
        var windows = new[] { primary, secondary }.Where(window => window is not null).Cast<RateLimitWindow>().ToList();

        var fiveHour = windows.FirstOrDefault(window => window.WindowDurationMinutes is >= 240 and <= 360);
        var weekly = windows.FirstOrDefault(window => window.WindowDurationMinutes is >= 9_000 and <= 11_000);

        if (fiveHour is null && primary is not null && primary.WindowDurationMinutes is null)
        {
            fiveHour = primary;
        }

        if (weekly is null && secondary is not null && secondary.WindowDurationMinutes is null)
        {
            weekly = secondary;
        }

        return new RateLimitsSnapshot(
            fiveHour is null ? null : fiveHour with { Label = "5 小时额度" },
            weekly is null ? null : weekly with { Label = "周额度" },
            DateTimeOffset.Now);
    }

    private static TokenUsageSnapshot ParseTokenUsage(JsonElement root)
    {
        if (!TryGetProperty(root, "summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Codex app-server 未返回 token 用量摘要。");
        }

        var lifetimeTokens = ReadInteger(summary, "lifetimeTokens", "lifetime_tokens");
        long? todayTokens = null;
        if (TryGetProperty(root, "dailyUsageBuckets", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
        {
            todayTokens = 0;
            var today = DateTimeOffset.Now.Date;
            foreach (var bucket in buckets.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object ||
                    !TryGetProperty(bucket, "startDate", out var startDate) ||
                    startDate.ValueKind != JsonValueKind.String ||
                    !DateOnly.TryParse(startDate.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                    date != DateOnly.FromDateTime(today))
                {
                    continue;
                }

                todayTokens = ReadInteger(bucket, "tokens", "totalTokens");
                break;
            }
        }

        return new TokenUsageSnapshot(todayTokens, lifetimeTokens, DateTimeOffset.Now);
    }

    private static RateLimitWindow? ParseWindow(JsonElement rateLimits, string propertyName)
    {
        if (!TryGetProperty(rateLimits, propertyName, out var window) || window.ValueKind is JsonValueKind.Null)
        {
            return null;
        }

        if (window.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var used = ReadPercent(window, "usedPercent", "usedPercentage", "used");
        var remaining = ReadPercent(window, "remainingPercent", "remainingPercentage", "remaining");
        if (remaining is null && used is null)
        {
            return null;
        }

        var usedPercent = Clamp(used ?? 100 - remaining!.Value);
        var remainingPercent = Clamp(remaining ?? 100 - usedPercent);
        var resetsAt = ReadTimestamp(window, "resetsAt", "resetAt", "resets_at", "reset_at");
        var duration = ReadInteger(window, "windowDurationMins", "windowDurationMinutes", "window_duration_mins");
        return new RateLimitWindow(propertyName, remainingPercent, usedPercent, resetsAt, duration);
    }

    private static bool IdMatches(JsonElement id, int requestId) =>
        id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var numericId) && numericId == requestId ||
        id.ValueKind == JsonValueKind.String && id.GetString() == requestId.ToString(CultureInfo.InvariantCulture);

    private static string GetErrorMessage(JsonElement error)
    {
        if (TryGetProperty(error, "message", out var message) && message.ValueKind == JsonValueKind.String)
        {
            return message.GetString() ?? "Codex app-server 返回了未知错误。";
        }

        return "Codex app-server 返回了错误。";
    }

    private static JsonElement? FindRateLimits(JsonElement root)
    {
        if (TryGetProperty(root, "rateLimits", out var rateLimits) && rateLimits.ValueKind == JsonValueKind.Object)
        {
            return rateLimits;
        }

        if (TryGetProperty(root, "result", out var result) &&
            TryGetProperty(result, "rateLimits", out rateLimits) && rateLimits.ValueKind == JsonValueKind.Object)
        {
            return rateLimits;
        }

        return null;
    }

    private static double? ReadPercent(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(element, name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        return null;
    }

    private static long? ReadInteger(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            {
                return number;
            }
        }

        return null;
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(element, name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    return parsed;
                }

                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericTimestamp))
                {
                    return FromUnixTimestamp(numericTimestamp);
                }
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var timestamp))
            {
                return FromUnixTimestamp(timestamp);
            }
        }

        return null;
    }

    private static DateTimeOffset? FromUnixTimestamp(long timestamp)
    {
        try
        {
            return Math.Abs(timestamp) > 100_000_000_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
                : DateTimeOffset.FromUnixTimeSeconds(timestamp);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static double Clamp(double value) => Math.Clamp(value, 0, 100);

    private async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        const int maximumAttempts = 2;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(cancellationToken);
            }
            catch (Exception exception) when (
                attempt < maximumAttempts &&
                !cancellationToken.IsCancellationRequested &&
                exception is TimeoutException or InvalidOperationException or IOException)
            {
                Diagnostic?.Invoke($"attempt {attempt} failed, retrying: {exception.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            }
        }
    }
}
