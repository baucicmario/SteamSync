using Avalonia;
using System;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SteamSync.UI.ViewModels;
using SteamSync.UI.Views;

namespace SteamSync.UI;

public partial class App : Application
{
    private TrayMenu? _tray;
    private Func<MainWindow>? _getWindow;
    private bool _exiting;

    internal void OpenWindow()
    {
        if (_exiting || _getWindow == null) return;
        var window = _getWindow();
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var vm = new MainViewModel();
            async void Exit()
            {
                if (_exiting) return;
                _exiting = true;
                if (desktop.MainWindow != null) desktop.MainWindow.IsEnabled = false;
                try { await vm.ShutdownAsync(); }
                finally { Dispatcher.UIThread.Post(() => desktop.Shutdown()); }
            }

            vm.RequestExit = Exit;
            vm.UpdateAvailableChanged += version =>
                Dispatcher.UIThread.Post(() => _tray?.SetUpdateAvailable(version));

            try
            {
                _tray = new TrayMenu(OpenWindow, () =>
                {
                    if (!_exiting) vm.SyncNow();
                }, vm.PauseMonitoring, Exit, () =>
                {
                    if (_exiting) return;
                    vm.ShowUpdateBanner();
                    OpenWindow();
                });
            }
            catch (Exception ex) { vm.ReportTrayError(ex); }
            desktop.Exit += (_, _) => _tray?.Dispose();
            _getWindow = () =>
            {
                if (desktop.MainWindow is MainWindow existing) return existing;
                var window = new MainWindow { DataContext = vm };
                window.Closing += (_, e) =>
                {
                    if (_exiting || e.Cancel || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
                        return;
                    e.Cancel = true;
                    if (_tray == null) Exit();
                    else window.Hide();
                };
                desktop.MainWindow = window;
                return window;
            };
            vm.Settings.InitializeStartup();
            // Sign-in starts the scheduler without building a window or showing setup.
            if (_tray != null && Program.IsTrayLaunch(desktop.Args ?? [])) vm.StartAutomation();
            else Dispatcher.UIThread.Post(OpenWindow);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
