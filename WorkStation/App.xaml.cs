using System;
using System.Threading;
using System.Windows;

namespace WorkStation;

public partial class App : Application
{
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _wait;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool background = Array.Exists(e.Args, value => value.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\WorkStation.148D80A3.Activate", out bool first);
        if (!first)
        {
            if (!background) _activate.Set();
            Shutdown();
            return;
        }

        var view = new MainWindow();
        MainWindow = view;
        view.Start(background);
        _wait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) =>
            Dispatcher.InvokeAsync(view.Present), null, Timeout.Infinite, false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wait?.Unregister(null);
        _activate?.Dispose();
        base.OnExit(e);
    }
}
