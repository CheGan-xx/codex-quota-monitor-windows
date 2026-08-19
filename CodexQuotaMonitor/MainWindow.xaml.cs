using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace CodexQuotaMonitor;

public partial class MainWindow : Window
{
    private readonly CodexAppServerClient _client = new();
    private readonly LocalTokenUsageReader _localTokenUsageReader = new();
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly DispatcherTimer _countdownTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private RateLimitWindow? _mainWindow;
    private TokenUsageSnapshot? _tokenUsage;
    private bool _isRefreshing;
    private bool _isInitializing = true;
    private bool _previewSaved;
    private readonly string? _previewPath;

    public MainWindow()
    {
        _previewPath = Environment.GetCommandLineArgs()
            .FirstOrDefault(argument => argument.StartsWith("--preview=", StringComparison.OrdinalIgnoreCase))?
            ["--preview=".Length..]
            .Trim('"');
        InitializeComponent();
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _countdownTimer.Tick += (_, _) =>
        {
            UpdateCountdown();
            UpdateActivityState();
        };
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        PlaceAtDesktopCorner();
        StartupCheckBox.IsChecked = StartupManager.IsEnabled();
        Topmost = TopmostCheckBox.IsChecked == true;
        _isInitializing = false;
        ApplyRefreshInterval();
        _countdownTimer.Start();
        UpdateActivityState();

        if (!string.IsNullOrWhiteSpace(_previewPath))
        {
            var previewReset = new DateTimeOffset(2026, 8, 23, 18, 6, 6, TimeSpan.FromHours(8));
            RenderSnapshot(new RateLimitsSnapshot(
                FiveHour: null,
                Weekly: new RateLimitWindow("周额度", 89, 11, previewReset, 10_080),
                RetrievedAt: DateTimeOffset.Now));
            RenderTokenUsage(new TokenUsageSnapshot(27_559_454, 2_437_059_532, DateTimeOffset.Now, true, 136));
            SubtitleText.Text = DateTime.Now.ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            SetStatus("额度已同步 · 自动刷新中", isError: false);
            SavePreviewIfRequested();
            return;
        }

        await RefreshAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _refreshTimer.Stop();
        _countdownTimer.Stop();
        _lifetimeCancellation.Cancel();
        _client.Dispose();
        _lifetimeCancellation.Dispose();
    }

    private void PlaceAtDesktopCorner()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 18;
        Top = area.Bottom - Height - 18;
    }

    private void HeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeButtonClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseButtonClick(object sender, RoutedEventArgs e) => Close();

    private void SettingsButtonClick(object sender, RoutedEventArgs e) => SettingsPopup.IsOpen = !SettingsPopup.IsOpen;

    private async void RefreshButtonClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void RefreshIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            ApplyRefreshInterval();
        }
    }

    private void TopmostChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing)
        {
            Topmost = TopmostCheckBox.IsChecked == true;
        }
    }

    private void StartupChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        try
        {
            StartupManager.SetEnabled(StartupCheckBox.IsChecked == true);
            SetStatus(StartupCheckBox.IsChecked == true ? "已开启开机自动启动" : "已关闭开机自动启动", isError: false);
        }
        catch (Exception exception)
        {
            _isInitializing = true;
            StartupCheckBox.IsChecked = StartupManager.IsEnabled();
            _isInitializing = false;
            SetStatus($"设置开机启动失败：{exception.Message}", isError: true);
        }
    }

    private void ApplyRefreshInterval()
    {
        if (RefreshIntervalComboBox.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return;
        }

        _refreshTimer.Stop();
        _refreshTimer.Interval = TimeSpan.FromSeconds(seconds);
        _refreshTimer.Start();
    }

    private async Task RefreshAsync()
    {
        if (_isRefreshing)
        {
            return;
        }

        _isRefreshing = true;
        RefreshButton.IsEnabled = false;
        SetStatus("正在从本机 app-server 更新", isError: false, isBusy: true);
        var tokenRefreshTask = RefreshTokenUsageAsync();

        try
        {
            var snapshot = await _client.GetRateLimitsAsync(_lifetimeCancellation.Token);
            RenderSnapshot(snapshot);
            await tokenRefreshTask;
            SubtitleText.Text = snapshot.RetrievedAt.LocalDateTime.ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            SetStatus(
                _tokenUsage is null
                    ? "额度已同步 · token统计不可用"
                    : _tokenUsage.IsRealtimeLocal
                        ? "额度与本机 token 已同步 · 自动刷新中"
                        : "额度已同步 · token 为账户延迟统计",
                isError: false);
            SavePreviewIfRequested();
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            var tokenUpdated = await tokenRefreshTask;
            SubtitleText.Text = tokenUpdated && _tokenUsage is not null
                ? _tokenUsage.RetrievedAt.LocalDateTime.ToString("HH:mm:ss", CultureInfo.CurrentCulture)
                : "更新失败";
            SetStatus(
                tokenUpdated
                    ? $"额度读取失败 · 本机 token 已更新 · {exception.Message}"
                    : $"读取失败，保留上次数据 · {exception.Message}",
                isError: true);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _isRefreshing = false;
        }
    }

    private async Task<bool> RefreshTokenUsageAsync()
    {
        try
        {
            _tokenUsage = await _localTokenUsageReader.ReadAsync(_lifetimeCancellation.Token);
            if (_tokenUsage.SessionCount == 0)
            {
                _tokenUsage = await _client.GetTokenUsageAsync(_lifetimeCancellation.Token);
            }

            RenderTokenUsage(_tokenUsage);
            return true;
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            RenderTokenUsage(_tokenUsage);
            return false;
        }
    }

    private void RenderSnapshot(RateLimitsSnapshot snapshot)
    {
        // A missing five-hour window is not rendered as an empty card. The weekly
        // window becomes the primary gauge instead.
        _mainWindow = snapshot.FiveHour ?? snapshot.Weekly;

        if (_mainWindow is null)
        {
            MainGauge.Value = 0;
            GaugePercentText.Text = "—";
            MainMetricLabel.Text = "额度不可用";
            MainWindowHint.Text = "app-server 未提供窗口";
            UpdateCountdown();
            return;
        }

        var showingFiveHour = snapshot.FiveHour is not null;
        MainMetricLabel.Text = showingFiveHour ? "5 小时额度" : "本周额度";
        MainWindowHint.Text = FormatWindowDuration(_mainWindow.WindowDurationMinutes);
        MainGauge.Value = _mainWindow.RemainingPercent;
        GaugePercentText.Text = $"{_mainWindow.RemainingPercent:0.#}%";
        UpdateCountdown();
    }

    private void UpdateCountdown()
    {
        if (_mainWindow?.ResetsAt is not { } reset)
        {
            GaugeCountdownText.Text = "--:--:--";
            return;
        }

        var remaining = reset - DateTimeOffset.Now;
        if (remaining <= TimeSpan.Zero)
        {
            GaugeCountdownText.Text = "等待刷新";
            return;
        }

        GaugeCountdownText.Text = remaining.Days > 0
            ? $"{remaining.Days}天 {remaining.Hours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}"
            : $"{(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}";
    }

    private void UpdateActivityState()
    {
        var snapshot = ActivityStateStore.Read();
        SetTrafficState(snapshot.State);
        ActivityStateText.Text = snapshot.State switch
        {
            CodexActivityState.Waiting => "红灯 · 等待处理",
            CodexActivityState.Working => "黄灯 · 工作中",
            CodexActivityState.Done => "绿灯 · 可以验收",
            _ => "暗灯 · 空闲待命"
        };
        ActivityStateText.ToolTip = string.IsNullOrWhiteSpace(snapshot.Message)
            ? $"状态更新时间：{(snapshot.UpdatedAt == DateTimeOffset.MinValue ? "暂无" : snapshot.UpdatedAt.ToLocalTime().ToString("HH:mm:ss"))}"
            : snapshot.Message;
    }

    private void SetTrafficState(CodexActivityState state)
    {
        ConfigureLight(GreenLight, Color.FromRgb(51, 211, 101), active: false);
        ConfigureLight(YellowLight, Color.FromRgb(255, 204, 42), active: false);
        ConfigureLight(RedLight, Color.FromRgb(255, 69, 58), active: false);

        switch (state)
        {
            case CodexActivityState.Waiting:
                ConfigureLight(RedLight, Color.FromRgb(255, 69, 58), active: true);
                break;
            case CodexActivityState.Working:
                ConfigureLight(YellowLight, Color.FromRgb(255, 204, 42), active: true);
                break;
            case CodexActivityState.Done:
                ConfigureLight(GreenLight, Color.FromRgb(51, 211, 101), active: true);
                break;
        }
    }

    private void RenderTokenUsage(TokenUsageSnapshot? usage)
    {
        TodayTokenText.Text = usage?.TodayTokens is { } today
            ? FormatTokenCount(today)
            : "—";
        LifetimeTokenText.Text = usage?.LifetimeTokens is { } lifetime
            ? FormatTokenCount(lifetime)
            : "—";
        TodayTokenHint.Text = usage is null
            ? "本机会话不可用"
            : usage.IsRealtimeLocal
                ? $"{DateTime.Now:yyyy年M月d日} · 实时"
                : "账户服务延迟统计";
        LifetimeTokenHint.Text = usage?.RetrievedAt is { } retrieved
            ? usage.IsRealtimeLocal
                ? $"{usage.SessionCount} 个本机会话 · {retrieved.ToLocalTime():HH:mm:ss}"
                : $"账户统计 · {retrieved.ToLocalTime():HH:mm:ss}"
            : "账户统计";
        TodayTokenText.ToolTip = usage?.TodayTokens is { } exactToday
            ? $"{exactToday:N0} token\n{(usage.IsRealtimeLocal ? "按本机时区统计，包含输入、缓存输入和输出" : "账户服务返回，可能延迟")}"
            : "今日 token 数据不可用";
        LifetimeTokenText.ToolTip = usage?.LifetimeTokens is { } exactLifetime
            ? $"{exactLifetime:N0} token\n{(usage.IsRealtimeLocal ? "仅含本机保留会话，包含缓存输入" : "账户服务返回，可能延迟")}"
            : "累计 token 数据不可用";
    }

    private static string FormatTokenCount(long tokens)
    {
        return tokens switch
        {
            >= 1_000_000_000 => $"{tokens / 1_000_000_000d:0.#}B",
            >= 1_000_000 => $"{tokens / 1_000_000d:0.#}M",
            >= 1_000 => $"{tokens / 1_000d:0.#}K",
            _ => tokens.ToString("N0", CultureInfo.InvariantCulture)
        };
    }

    private static void ConfigureLight(Ellipse light, Color color, bool active)
    {
        light.Fill = new SolidColorBrush(color) { Opacity = active ? 1 : 0.22 };
        light.Stroke = new SolidColorBrush(color) { Opacity = active ? 0.72 : 0.22 };
        light.Effect = active
            ? new DropShadowEffect { Color = color, BlurRadius = 24, ShadowDepth = 0, Opacity = 0.78 }
            : null;
    }

    private static string FormatWindowDuration(long? minutes) => minutes switch
    {
        300 => "滚动 5 小时窗口",
        10_080 => "滚动 7 天窗口",
        > 0 => $"{minutes / 60d:0.#} 小时窗口",
        _ => "滚动额度窗口"
    };

    private void SetStatus(string text, bool isError, bool isBusy = false)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
        ConnectionDot.Fill = new SolidColorBrush(isError
            ? Color.FromRgb(255, 95, 86)
            : isBusy
                ? Color.FromRgb(224, 167, 47)
                : Color.FromRgb(58, 196, 105));
    }

    private void SavePreviewIfRequested()
    {
        var previewPath = _previewPath ?? Environment.GetEnvironmentVariable("CODEX_QUOTA_PREVIEW_PATH");
        if (_previewSaved || string.IsNullOrWhiteSpace(previewPath))
        {
            return;
        }

        _previewSaved = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            UpdateLayout();
            var width = Math.Max(1, (int)Math.Ceiling(ActualWidth));
            var height = Math.Max(1, (int)Math.Ceiling(ActualHeight));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(this);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new FileStream(previewPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            encoder.Save(stream);
        });
    }
}
