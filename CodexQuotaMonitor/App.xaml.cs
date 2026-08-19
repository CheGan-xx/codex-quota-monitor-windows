using System.Windows;
using System.Threading;

namespace CodexQuotaMonitor;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (ActivityStateStore.TryHandleCommandLine(e.Args))
        {
            Shutdown(0);
            return;
        }

        _singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: @"Local\CodexQuotaMonitor.SingleInstance",
            createdNew: out var createdNew);
        _ownsSingleInstanceMutex = createdNew;

        if (!createdNew)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstanceMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
        }

        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
