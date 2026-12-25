using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamSync.Core.Data;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Updates;

namespace SteamSync.UI.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private static readonly TimeSpan StartupUpdateDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(24);

    [ObservableProperty]
    private ViewModelBase _currentPage;

    private readonly GameListViewModel _gameListViewModel;
    private readonly SettingsViewModel _settingsViewModel;
    private readonly AppUpdater _updater = new();

    private CancellationTokenSource? _updateLoopCts;
    private CancellationTokenSource? _downloadCts;
    private Task _updateLoopTask = Task.CompletedTask;
    private UpdateInfo? _availableUpdate;
    private string? _verifiedInstallerPath;
    private Version? _verifiedInstallerVersion;
    private bool _shuttingDown;

    public SettingsViewModel Settings => _settingsViewModel;
    public string AppVersionText => $"SteamSync v{_updater.CurrentVersionText}";
    public Action? RequestExit { get; set; }
    public event Action<string?>? UpdateAvailableChanged;

    [ObservableProperty]
    private bool _hasUpdate;

    [ObservableProperty]
    private bool _isUpdateBannerVisible;

    [ObservableProperty]
    private string _updateTitle = string.Empty;

    [ObservableProperty]
    private string _updateSummary = string.Empty;

    [ObservableProperty]
    private bool _hasUpdateSummary;

    [ObservableProperty]
    private Uri _updateReleaseUrl = new(AppUpdater.ReleasesPageUrl);

    [ObservableProperty]
    private string _updateStatusMessage = string.Empty;

    [ObservableProperty]
    private bool _hasUpdateStatusMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    private bool _isDownloadingUpdate;

    [ObservableProperty]
    private double _updateDownloadPercent;

    [ObservableProperty]
    private string _updateButtonText = "Update Now";

    private bool _started;
    public void SyncNow() => _gameListViewModel.TraySync();
    public void PauseMonitoring(bool paused) => _gameListViewModel.PauseMonitoring(paused);
    public void ReportTrayError(Exception ex) =>
        _gameListViewModel.Logger.LogError("Tray", "Tray unavailable. Closing will exit.", ex);

    public void ShowUpdateBanner()
    {
        if (HasUpdate) IsUpdateBannerVisible = true;
    }

    public void StartAutomation()
    {
        if (_started) return;
        _started = true;
        Settings.Saved += _gameListViewModel.ConfigureAutomation;
        Settings.WatchChanged += enabled =>
        {
            _gameListViewModel.WatchChanges = enabled;
            _gameListViewModel.ConfigureAutomation();
        };
        Settings.AutoCheckUpdatesChanged += ConfigureUpdateChecks;
        _gameListViewModel.ConfigureAutomation();
        ConfigureUpdateChecks();
    }

    public MainViewModel()
    {
        var logger = new SyncLogger(writeToDisk: true, post: action => Avalonia.Threading.Dispatcher.UIThread.Post(action));

        var settings = new SettingsStore(AppSettings.GetSettingsFilePath());
        _settingsViewModel = new SettingsViewModel(settings);
        _settingsViewModel.CurrentVersionText = $"v{_updater.CurrentVersionText}";
        _settingsViewModel.CheckForUpdatesAction = () => CheckForUpdatesAsync(userInitiated: true);
        _settingsViewModel.InstallUpdateAction = InstallUpdateAsync;
        _gameListViewModel = new GameListViewModel(settings, AppSettings.GetAppDataDirectory(), logger);
        _gameListViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GameListViewModel.IsBusy))
                Settings.CanSaveDuringSync = !_gameListViewModel.IsBusy;
        };
        _currentPage = _gameListViewModel;
        _ = _gameListViewModel.LoadAsync();
    }

    private void ConfigureUpdateChecks()
    {
        if (_shuttingDown) return;
        _updateLoopCts?.Cancel();
        _updateLoopCts = null;
        if (!Settings.AutoCheckUpdates) return;

        var cts = new CancellationTokenSource();
        _updateLoopCts = cts;
        _updateLoopTask = RunUpdateLoopAsync(cts);
    }

    private async Task RunUpdateLoopAsync(CancellationTokenSource cts)
    {
        using (cts)
        {
            var token = cts.Token;
            var delay = StartupUpdateDelay;
            try
            {
                while (true)
                {
                    await Task.Delay(delay, token);
                    token.ThrowIfCancellationRequested();
                    if (Settings.AutoCheckUpdates && !IsDownloadingUpdate)
                        await CheckForUpdatesAsync(userInitiated: false, token);
                    delay = UpdateCheckInterval;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (_updateLoopCts == cts) _updateLoopCts = null;
            }
        }
    }

    internal async Task CheckForUpdatesAsync(bool userInitiated, CancellationToken externalToken = default)
    {
        if (_shuttingDown || IsDownloadingUpdate || Settings.IsCheckingForUpdates) return;
        Settings.IsCheckingForUpdates = true;
        if (userInitiated) Settings.UpdateStatusMessage = "Checking for updates...";

        try
        {
            var result = await _updater.CheckForUpdateAsync(externalToken);
            if (!result.Succeeded)
            {
                _gameListViewModel.Logger.Log("Updates", $"Update check failed: {result.Error}");
                if (userInitiated) Settings.UpdateStatusMessage = $"Could not check for updates: {result.Error}";
                return;
            }

            if (result.Update is { } update)
            {
                var versionText = AppUpdater.FormatVersion(update.Version);
                bool isNewVersion = _availableUpdate?.Version != update.Version;
                _availableUpdate = update;
                if (_verifiedInstallerVersion != update.Version)
                {
                    _verifiedInstallerPath = null;
                    _verifiedInstallerVersion = null;
                    UpdateButtonText = "Update Now";
                }
                else
                {
                    UpdateButtonText = "Install Update";
                }

                UpdateTitle = $"SteamSync v{versionText} is available";
                UpdateSummary = update.Summary;
                HasUpdateSummary = !string.IsNullOrEmpty(update.Summary);
                UpdateReleaseUrl = new Uri(update.ReleaseUrl);
                HasUpdate = true;
                InstallUpdateCommand.NotifyCanExecuteChanged();
                if (isNewVersion || userInitiated)
                {
                    UpdateStatusMessage = string.Empty;
                    HasUpdateStatusMessage = false;
                    IsUpdateBannerVisible = true;
                }

                Settings.UpdateVersionText = versionText;
                Settings.UpdateReleaseUrl = new Uri(update.ReleaseUrl);
                Settings.HasUpdate = true;
                Settings.UpdateStatusMessage = $"Update available: v{versionText}";
                UpdateAvailableChanged?.Invoke(versionText);
                return;
            }

            _availableUpdate = null;
            _verifiedInstallerPath = null;
            _verifiedInstallerVersion = null;
            HasUpdate = false;
            InstallUpdateCommand.NotifyCanExecuteChanged();
            IsUpdateBannerVisible = false;
            UpdateStatusMessage = string.Empty;
            HasUpdateStatusMessage = false;
            Settings.HasUpdate = false;
            Settings.UpdateVersionText = string.Empty;
            UpdateAvailableChanged?.Invoke(null);
            if (userInitiated) Settings.UpdateStatusMessage = "You're up to date.";
        }
        catch (OperationCanceledException) when (externalToken.IsCancellationRequested || _shuttingDown) { }
        finally
        {
            Settings.IsCheckingForUpdates = false;
        }
    }

    private bool CanInstallUpdate() => !IsDownloadingUpdate && _availableUpdate != null;

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (_shuttingDown || IsDownloadingUpdate || _availableUpdate is not { } update) return;

        IsDownloadingUpdate = true;
        Settings.IsDownloadingUpdate = true;
        UpdateDownloadPercent = 0;
        HasUpdateStatusMessage = true;
        IsUpdateBannerVisible = true;

        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        try
        {
            string installerPath;
            if (_verifiedInstallerPath is { } cached &&
                _verifiedInstallerVersion == update.Version &&
                System.IO.File.Exists(cached))
            {
                installerPath = cached;
                UpdateDownloadPercent = 100;
            }
            else
            {
                UpdateStatusMessage = "Downloading installer...";
                Settings.UpdateStatusMessage = $"Downloading v{AppUpdater.FormatVersion(update.Version)}...";
                var progress = new Progress<double>(ratio =>
                {
                    var pct = Math.Round(ratio * 100);
                    UpdateDownloadPercent = pct;
                    UpdateStatusMessage = $"Downloading installer... {pct:0}%";
                });
                installerPath = await _updater.DownloadAndVerifyAsync(update, progress, cts.Token);
                _verifiedInstallerPath = installerPath;
                _verifiedInstallerVersion = update.Version;
                UpdateButtonText = "Install Update";
            }

            if (_gameListViewModel.IsBusy)
            {
                UpdateStatusMessage = "Download verified. Finish the active sync, then click Install Update.";
                Settings.UpdateStatusMessage = UpdateStatusMessage;
                return;
            }

            UpdateStatusMessage = "Starting installer...";
            Settings.UpdateStatusMessage = "Starting installer...";
            _updater.LaunchInstaller(installerPath);
            RequestExit?.Invoke();
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex)
        {
            _gameListViewModel.Logger.LogError("Updates", "Update download or launch failed.", ex);
            UpdateStatusMessage = $"Update failed: {ex.Message}";
            Settings.UpdateStatusMessage = UpdateStatusMessage;
        }
        finally
        {
            if (_downloadCts == cts) _downloadCts = null;
            cts.Dispose();
            IsDownloadingUpdate = false;
            Settings.IsDownloadingUpdate = false;
            InstallUpdateCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void DismissUpdateBanner() => IsUpdateBannerVisible = false;

    public async Task ShutdownAsync()
    {
        _shuttingDown = true;
        _updateLoopCts?.Cancel();
        _downloadCts?.Cancel();
        try
        {
            try { await _updateLoopTask; }
            catch (OperationCanceledException) { }
            await _gameListViewModel.ShutdownAsync();
        }
        finally
        {
            _updater.Dispose();
            await _gameListViewModel.Logger.DisposeAsync();
        }
    }

    [RelayCommand]
    private void NavigateToGames() => CurrentPage = _gameListViewModel;

    [RelayCommand]
    private async Task NavigateToSettingsAsync()
    {
        CurrentPage = _settingsViewModel;
        await _settingsViewModel.RefreshProfilesAsync();
    }
}
