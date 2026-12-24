using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace SteamSync.UI;

internal sealed class TrayMenu : IDisposable
{
    private const string IconUri = "avares://SteamSync.UI/Assets/avalonia-logo.ico";
    private const string PauseText = "Pause Monitoring";
    private const string ResumeText = "Resume Monitoring";

    private readonly Action _open;
    private readonly Action _sync;
    private readonly Action<bool> _pause;
    private readonly Action _exit;
    private readonly NativeMenuItem _openItem;
    private readonly NativeMenuItem _syncItem;
    private readonly NativeMenuItem _pauseItem;
    private readonly NativeMenuItem _exitItem;
    private readonly TrayIcon _trayIcon;
    private readonly TrayIcons? _registeredIcons;

    private bool _paused;
    private bool _disposed;

    public TrayMenu(Action open, Action sync, Action<bool> pause, Action exit)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(sync);
        ArgumentNullException.ThrowIfNull(pause);
        ArgumentNullException.ThrowIfNull(exit);

        _open = open;
        _sync = sync;
        _pause = pause;
        _exit = exit;

        var icon = LoadIcon();

        _openItem = new NativeMenuItem("Open");
        _syncItem = new NativeMenuItem("Sync Now");
        _pauseItem = new NativeMenuItem(PauseText);
        _exitItem = new NativeMenuItem("Exit");

        _openItem.Click += OnOpenClick;
        _syncItem.Click += OnSyncClick;
        _pauseItem.Click += OnPauseClick;
        _exitItem.Click += OnExitClick;

        var menu = new NativeMenu();
        menu.Items.Add(_openItem);
        menu.Items.Add(_syncItem);
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_exitItem);

        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "SteamSync",
            Menu = menu,
            IsVisible = true,
        };
        _trayIcon.Clicked += OnClicked;

        if (Application.Current is { } app)
        {
            var icons = TrayIcon.GetIcons(app);
            if (icons is null)
            {
                icons = new TrayIcons();
                TrayIcon.SetIcons(app, icons);
            }

            icons.Add(_trayIcon);
            _registeredIcons = icons;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _trayIcon.IsVisible = false;
        _trayIcon.Clicked -= OnClicked;
        _openItem.Click -= OnOpenClick;
        _syncItem.Click -= OnSyncClick;
        _pauseItem.Click -= OnPauseClick;
        _exitItem.Click -= OnExitClick;
        _trayIcon.Menu = null;
        _registeredIcons?.Remove(_trayIcon);
        _trayIcon.Dispose();
    }

    private static WindowIcon LoadIcon()
    {
        using var stream = AssetLoader.Open(new Uri(IconUri));
        return new WindowIcon(stream);
    }

    private void OnClicked(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            _open();
        }
    }

    private void OnOpenClick(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            _open();
        }
    }

    private void OnSyncClick(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            _sync();
        }
    }

    private void OnPauseClick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _paused = !_paused;
        _pauseItem.Header = _paused ? ResumeText : PauseText;
        _pause(_paused);
    }

    private void OnExitClick(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            _exit();
        }
    }
}
