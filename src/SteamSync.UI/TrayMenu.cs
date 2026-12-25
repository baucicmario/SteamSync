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
    private readonly Action _openUpdate;
    private readonly NativeMenu _menu;
    private readonly NativeMenuItem _openItem;
    private readonly NativeMenuItem _updateItem;
    private readonly NativeMenuItem _syncItem;
    private readonly NativeMenuItem _pauseItem;
    private readonly NativeMenuItem _exitItem;
    private readonly TrayIcon _trayIcon;
    private readonly TrayIcons? _registeredIcons;

    private bool _paused;
    private bool _updateShown;
    private bool _disposed;

    public TrayMenu(Action open, Action sync, Action<bool> pause, Action exit, Action? openUpdate = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(sync);
        ArgumentNullException.ThrowIfNull(pause);
        ArgumentNullException.ThrowIfNull(exit);

        _open = open;
        _sync = sync;
        _pause = pause;
        _exit = exit;
        _openUpdate = openUpdate ?? open;

        var icon = LoadIcon();

        _openItem = new NativeMenuItem("Open");
        _updateItem = new NativeMenuItem("Update Available");
        _syncItem = new NativeMenuItem("Sync Now");
        _pauseItem = new NativeMenuItem(PauseText);
        _exitItem = new NativeMenuItem("Exit");

        _openItem.Click += OnOpenClick;
        _updateItem.Click += OnUpdateClick;
        _syncItem.Click += OnSyncClick;
        _pauseItem.Click += OnPauseClick;
        _exitItem.Click += OnExitClick;

        _menu = new NativeMenu();
        _menu.Items.Add(_openItem);
        _menu.Items.Add(_syncItem);
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(new NativeMenuItemSeparator());
        _menu.Items.Add(_exitItem);

        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "SteamSync",
            Menu = _menu,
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

    public void SetUpdateAvailable(string? version)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(version))
        {
            if (_updateShown)
            {
                _menu.Items.Remove(_updateItem);
                _updateShown = false;
            }
            _trayIcon.ToolTipText = "SteamSync";
            return;
        }

        _updateItem.Header = $"Update v{version} Available...";
        if (!_updateShown)
        {
            _menu.Items.Insert(1, _updateItem);
            _updateShown = true;
        }
        _trayIcon.ToolTipText = $"SteamSync — Update v{version} available";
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
        _updateItem.Click -= OnUpdateClick;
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

    private void OnUpdateClick(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            _openUpdate();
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
