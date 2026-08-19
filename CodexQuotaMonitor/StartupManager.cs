using Microsoft.Win32;
using System.IO;

namespace CodexQuotaMonitor;

public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CodexQuotaMonitor";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        if (key?.GetValue(ValueName) is not string value || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var executable = GetCurrentExecutable();
        if (executable is null)
        {
            return false;
        }

        var configuredExecutable = value.Trim().Trim('"');
        return File.Exists(configuredExecutable) &&
               string.Equals(
                   Path.GetFullPath(configuredExecutable),
                   Path.GetFullPath(executable),
                   StringComparison.OrdinalIgnoreCase);
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("无法打开当前用户的启动项配置。");

        if (!enabled)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        var executable = GetCurrentExecutable();
        if (executable is null)
        {
            throw new InvalidOperationException("无法确定程序路径。");
        }

        key.SetValue(ValueName, $"\"{executable}\"", RegistryValueKind.String);
    }

    private static string? GetCurrentExecutable()
    {
        var executable = Environment.ProcessPath;
        return string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)
            ? null
            : executable;
    }
}
