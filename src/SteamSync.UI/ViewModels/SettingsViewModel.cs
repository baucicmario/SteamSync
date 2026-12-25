using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamSync.Core.Models;
using SteamSync.Core.Data;
using SteamSync.Core.Steam;

namespace SteamSync.UI.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly SettingsStore _store;
    public event Action? Saved;
    internal event Action<bool>? WatchChanged;
    internal event Action? AutoCheckUpdatesChanged;
    internal Func<Task>? CheckForUpdatesAction { get; set; }
    internal Func<Task>? InstallUpdateAction { get; set; }

    [ObservableProperty] private string _currentVersionText = "v1.0.0";
    [ObservableProperty] private string _updateStatusMessage = "";
    [ObservableProperty] private string _updateVersionText = "";
    [ObservableProperty] private Uri _updateReleaseUrl = new(SteamSync.Core.Updates.AppUpdater.ReleasesPageUrl);
    [ObservableProperty] private bool _hasUpdate;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    private bool _isCheckingForUpdates;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    private bool _isDownloadingUpdate;

    public bool AutoCheckUpdates
    {
        get => _store.Current.AutoCheckUpdates;
        set
        {
            if (value == AutoCheckUpdates) return;
            if (SaveSwitch(s => s.AutoCheckUpdates = value, out var error))
            {
                UpdateStatusMessage = value
                    ? "Automatic update checks are on."
                    : "Automatic update checks are off.";
                AutoCheckUpdatesChanged?.Invoke();
            }
            else UpdateStatusMessage = error;
            OnPropertyChanged();
        }
    }

    private bool CanCheckForUpdates() => !IsCheckingForUpdates && !IsDownloadingUpdate;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync()
        => CheckForUpdatesAction?.Invoke() ?? Task.CompletedTask;

    private bool CanInstallUpdate() => HasUpdate && !IsCheckingForUpdates && !IsDownloadingUpdate;

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private Task InstallUpdateAsync()
        => InstallUpdateAction?.Invoke() ?? Task.CompletedTask;

    partial void OnHasUpdateChanged(bool value) => InstallUpdateCommand.NotifyCanExecuteChanged();

    [ObservableProperty] private bool _watchChanges;
    partial void OnWatchChangesChanged(bool value) => WatchChanged?.Invoke(value);
    private bool _startWithWindows;
    [ObservableProperty] private string _startupMessage = "";

    internal void InitializeStartup()
    {
        try { _startWithWindows = StartupRegistration.Initialize(); }
        catch (Exception ex) { StartupMessage = ex.Message; }
        OnPropertyChanged(nameof(StartWithWindows));
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (value == _startWithWindows) return;
            try
            {
                StartupRegistration.SetEnabled(value);
                _startWithWindows = value;
                StartupMessage = "";
            }
            catch (Exception ex) { StartupMessage = ex.Message; }
            OnPropertyChanged();
        }
    }
    public string OwnershipStatus => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STEAMSYNC_STEAM_WEB_API_KEY"))
        ? "Native Steam ownership checks are off. Set STEAMSYNC_STEAM_WEB_API_KEY and restart SteamSync to enable them."
        : "Steam Web API key detected. Sync checks ownership for each selected profile. See Logs for unavailable libraries.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    [NotifyCanExecuteChangedFor(nameof(EnableLiveArtworkCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisableLiveArtworkCommand))]
    private bool _canSaveDuringSync = true;

    // This switch commits only the opt-in. Never implicitly save unrelated form edits.
    public bool AutoSyncEnabled
    {
        get => _store.Current.AutoSyncEnabled;
        set
        {
            if (value == AutoSyncEnabled) return;
            if (SaveSwitch(s => s.AutoSyncEnabled = value, out var error))
            {
                AutomationMessage = AutomationSummary();
                Saved?.Invoke();
            }
            else AutomationMessage = error;
            OnPropertyChanged();
        }
    }

    [ObservableProperty] private string _automationMessage = "";
    [ObservableProperty] private string _liveArtworkMessage = "";
    public bool LiveArtworkEnabled
    {
        get => _store.Current.UseLiveArtwork;
        set
        {
            if (value == LiveArtworkEnabled) return;
            if (value) EnableLiveArtwork();
            else DisableLiveArtwork();
            OnPropertyChanged();
        }
    }

    private string AutomationSummary() => !AutoSyncEnabled ? "Automatic sync is off." :
        _store.Current.SelectedProfiles is not { Count: > 0 }
            ? "Discovery is on. Select a Steam profile and save settings to sync."
            : $"Automatic sync is on. First check after 10 seconds, then every {_store.Current.AutoSyncMinutes} minutes.";

    private bool SaveSwitch(Action<AppSettings> change, out string error)
    {
        error = "Wait for the current operation to finish.";
        if (!CanSaveDuringSync) return false;
        if (_store.LoadError != null)
        {
            error = "Repair and save Settings before changing this option.";
            return false;
        }
        try { _store.Save(change); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Text.Json.JsonException)
        {
            error = $"Could not save this option. {ex.Message}";
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveDuringSync))]
    private void EnableLiveArtwork()
    {
        if (!CanSaveDuringSync) return;
        var root = _store.Current.SteamInstallPath ?? SteamPathResolver.GetSteamInstallPath();
        if (root == null || !File.Exists(Path.Combine(root, "steam.exe")))
        {
            LiveArtworkMessage = "Steam installation not found. Check the Steam path first.";
            return;
        }
        if (_store.LoadError != null)
        {
            LiveArtworkMessage = "Repair and save Settings before enabling the debugger.";
            return;
        }
        var previous = _store.Current.OwnedDebuggerMarkerId;
        try
        {
            var owner = SteamDebuggerMarker.Enable(root, previous);
            if (!SaveSwitch(s => { s.LiveArtworkEnabled = true; s.OwnedDebuggerMarkerId = owner; }, out var error))
            {
                if (owner != previous && !SteamDebuggerMarker.RemoveOwned(root, owner))
                    error += " Debugger marker remains.";
                LiveArtworkMessage = error;
            }
            else LiveArtworkMessage = "Enabled. Restart Steam if live updates are unavailable.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LiveArtworkMessage = "Could not create the Steam debugger marker. Check folder permissions.";
        }
        OnPropertyChanged(nameof(LiveArtworkEnabled));
    }

    [RelayCommand(CanExecute = nameof(CanSaveDuringSync))]
    private void DisableLiveArtwork()
    {
        if (!CanSaveDuringSync) return;
        var owner = _store.Current.OwnedDebuggerMarkerId;
        var root = _store.Current.SteamInstallPath ?? SteamPathResolver.GetSteamInstallPath();
        if (!SaveSwitch(s => s.LiveArtworkEnabled = false, out var error))
        {
            LiveArtworkMessage = error;
            return;
        }
        bool removed = root != null && SteamDebuggerMarker.RemoveOwned(root, owner);
        LiveArtworkMessage = removed
            ? "Off. Fully exit Steam to close an active debugger."
            : "Refresh off. Debugger marker left in place. Steam may still allow debugging.";
        OnPropertyChanged(nameof(LiveArtworkEnabled));
    }

    [ObservableProperty]
    private int _autoSyncMinutes;

    private bool NeedsSetup => _store.LoadError == null && !_store.Current.SteamGridDbSetupDismissed &&
        string.IsNullOrWhiteSpace(_store.Current.SteamGridDbApiKey);

    public SteamGridDbSetupViewModel? CreateSetup() => NeedsSetup ? new(_store) : null;

    public void FinishSetup()
    {
        SteamGridDbApiKey = _store.Current.SteamGridDbApiKey;
        if (!NeedsSetup) return;
        try { _store.Save(s => s.SteamGridDbSetupDismissed = true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = "Could not save your SteamGridDB setup preference. You may be prompted again.";
        }
    }
    public ObservableCollection<SteamProfileChoice> Profiles { get; } = new();
    public ObservableCollection<LauncherPriorityItem> LauncherPriority { get; } = new();

    // The library can dismiss the prompt while this settings view model is inactive.
    private bool? _pendingReviewPrompt;
    public bool ShowMatchReviewPrompt
    {
        get => _pendingReviewPrompt ?? _store.Current.ShowMatchReviewPrompt;
        set => SetProperty(ref _pendingReviewPrompt, value);
    }

    [ObservableProperty]
    private string _steamGridDbApiKey = string.Empty;

    [ObservableProperty]
    private bool _sortUninstalledLast = true;

    [ObservableProperty]
    private bool _detectEpic = true;

    [ObservableProperty]
    private bool _detectGog = true;

    [ObservableProperty]
    private bool _detectUbisoft = true;

    [ObservableProperty]
    private bool _detectEa = true;

    [ObservableProperty]
    private bool _detectBattleNet = true;

    [ObservableProperty]
    private bool _detectRockstar = true;

    [ObservableProperty]
    private bool _detectXbox = true;

    [ObservableProperty]
    private ObservableCollection<string> _customScanDirectories = new();

    [ObservableProperty]
    private string _newDirectoryPath = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public SettingsViewModel(SettingsStore store)
    {
        _store = store;
        var settings = store.Current;
        SteamGridDbApiKey = settings.SteamGridDbApiKey;
        AutomationMessage = AutomationSummary();
        LiveArtworkMessage = LiveArtworkEnabled ? "Live refresh requested. Steam must start with debugging enabled." : "Live refresh is off.";
        AutoSyncMinutes = settings.AutoSyncMinutes;
        SortUninstalledLast = settings.SortUninstalledLast;
        DetectEpic = settings.DetectEpic;
        DetectGog = settings.DetectGog;
        DetectUbisoft = settings.DetectUbisoft;
        DetectEa = settings.DetectEa;
        DetectBattleNet = settings.DetectBattleNet;
        DetectRockstar = settings.DetectRockstar;
        DetectXbox = settings.DetectXbox;
        CustomScanDirectories = new(settings.CustomScanDirectories);
        LoadLauncherPriority(settings.LauncherPriority);
        StatusMessage = store.LoadError ?? "";
    }

    private static string DisplayNameForPlatform(string platformId) => platformId switch
    {
        "GOG" => "GOG Galaxy",
        "Ubisoft" => "Ubisoft Connect",
        "EA" => "EA App",
        "BattleNet" => "Battle.net",
        "Rockstar" => "Rockstar Games Launcher",
        "Epic" => "Epic Games",
        "Xbox" => "Xbox / Windows Store",
        _ => platformId
    };

    private void LoadLauncherPriority(System.Collections.Generic.IEnumerable<string>? order)
    {
        LauncherPriority.Clear();
        foreach (var id in AppSettings.NormalizeLauncherPriority(order))
            LauncherPriority.Add(new LauncherPriorityItem(id, DisplayNameForPlatform(id)));
        RefreshPriorityRanks();
    }

    private void RefreshPriorityRanks()
    {
        for (int i = 0; i < LauncherPriority.Count; i++)
        {
            var item = LauncherPriority[i];
            item.Rank = i + 1;
            item.CanMoveUp = i > 0;
            item.CanMoveDown = i < LauncherPriority.Count - 1;
        }
    }

    public void MoveLauncherPriority(LauncherPriorityItem item, int targetIndex)
    {
        int oldIndex = LauncherPriority.IndexOf(item);
        if (oldIndex < 0) return;
        targetIndex = Math.Clamp(targetIndex, 0, LauncherPriority.Count - 1);
        if (oldIndex == targetIndex) return;
        LauncherPriority.Move(oldIndex, targetIndex);
        RefreshPriorityRanks();
    }

    [RelayCommand]
    private void MovePriorityUp(LauncherPriorityItem? item)
    {
        if (item == null) return;
        MoveLauncherPriority(item, LauncherPriority.IndexOf(item) - 1);
    }

    [RelayCommand]
    private void MovePriorityDown(LauncherPriorityItem? item)
    {
        if (item == null) return;
        MoveLauncherPriority(item, LauncherPriority.IndexOf(item) + 1);
    }

    [RelayCommand]
    private void ResetLauncherPriority() => LoadLauncherPriority(AppSettings.DefaultLauncherPriority);

    public async Task RefreshProfilesAsync()
    {
        try
        {
            var ids = await Task.Run(() => SteamPathResolver.GetUserIds(_store.Current.SteamInstallPath));
            foreach (var id in ids.Concat(_store.Current.SelectedProfiles ?? []).Distinct().Order())
            {
                if (Profiles.All(profile => profile.Id != id))
                    Profiles.Add(new SteamProfileChoice(id, _store.Current.SelectedProfiles?.Contains(id) == true));
            }
            if (Profiles.Count == 0) StatusMessage = "No Steam profiles found. Sign in to Steam first.";
        }
        catch (Exception ex) { StatusMessage = $"Could not load Steam profiles. {ex.Message}"; }
    }

    [RelayCommand(CanExecute = nameof(CanSaveDuringSync))]
    private void SaveSettings()
    {
        if (!CanSaveDuringSync) return;
        try
        {
            _store.Save(settings =>
            {
                settings.SteamGridDbApiKey = SteamGridDbApiKey.Trim();
                settings.AutoSyncMinutes = AutoSyncMinutes;
                settings.SortUninstalledLast = SortUninstalledLast;
                if (_pendingReviewPrompt is bool show) settings.ShowMatchReviewPrompt = show;
                if (Profiles.Count != 0)
                    settings.SelectedProfiles = Profiles.Where(p => p.Selected).Select(p => p.Id).ToList();
                settings.DetectEpic = DetectEpic;
                settings.DetectGog = DetectGog;
                settings.DetectUbisoft = DetectUbisoft;
                settings.DetectEa = DetectEa;
                settings.DetectBattleNet = DetectBattleNet;
                settings.DetectRockstar = DetectRockstar;
                settings.DetectXbox = DetectXbox;
                settings.CustomScanDirectories = CustomScanDirectories.ToList();
                settings.LauncherPriority = LauncherPriority.Select(p => p.PlatformId).ToList();
            });
            AutoSyncMinutes = _store.Current.AutoSyncMinutes;
            AutomationMessage = AutomationSummary();
            _pendingReviewPrompt = null;
            StatusMessage = "Settings saved successfully.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error saving settings: {ex.Message}";
            return;
        }
        Saved?.Invoke();
    }

    [RelayCommand]
    private async Task BrowseDirectoryAsync()
    {
        try
        {
            var parentWindow = Avalonia.Application.Current?.ApplicationLifetime is
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
                ? desktop.MainWindow : null;

            if (parentWindow?.StorageProvider == null)
            {
                StatusMessage = "File browser is not available.";
                return;
            }

            var folders = await parentWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Custom Scan Directory",
                AllowMultiple = true
            });

            if (folders != null && folders.Count > 0)
            {
                int addedCount = 0;
                foreach (var folder in folders)
                {
                    var localPath = folder.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(localPath) && Directory.Exists(localPath))
                    {
                        if (!CustomScanDirectories.Any(d => string.Equals(d, localPath, StringComparison.OrdinalIgnoreCase)))
                        {
                            CustomScanDirectories.Add(localPath);
                            addedCount++;
                        }
                    }
                }

                if (addedCount > 0)
                {
                    StatusMessage = addedCount == 1
                        ? "Scan directory added."
                        : $"{addedCount} scan directories added.";
                }
                else
                {
                    StatusMessage = "Selected directory is already in the list.";
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error opening folder browser: {ex.Message}";
        }
    }

    [RelayCommand]
    private void AddDirectory(string? path = null)
    {
        var targetPath = string.IsNullOrWhiteSpace(path) ? NewDirectoryPath : path;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        targetPath = targetPath.Trim();

        if (CustomScanDirectories.Any(d => string.Equals(d, targetPath, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = "Directory is already in the list.";
            return;
        }

        if (!Directory.Exists(targetPath))
        {
            StatusMessage = $"Directory does not exist: {targetPath}";
            return;
        }

        CustomScanDirectories.Add(targetPath);
        NewDirectoryPath = string.Empty;
        StatusMessage = $"Added directory: {targetPath}";
    }

    [RelayCommand]
    private void RemoveDirectory(string path)
    {
        if (CustomScanDirectories.Contains(path))
        {
            CustomScanDirectories.Remove(path);
        }
    }
}

public sealed class SteamProfileChoice(string id, bool selected)
{
    public string Id { get; } = id;
    public bool Selected { get; set; } = selected;
}

public partial class LauncherPriorityItem(string platformId, string displayName) : ObservableObject
{
    public string PlatformId { get; } = platformId;
    public string DisplayName { get; } = displayName;

    [ObservableProperty]
    private int _rank;

    [ObservableProperty]
    private bool _canMoveUp;

    [ObservableProperty]
    private bool _canMoveDown;
}
