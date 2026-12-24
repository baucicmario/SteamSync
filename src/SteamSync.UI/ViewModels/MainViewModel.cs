using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Threading.Tasks;
using SteamSync.Core.Data;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;

namespace SteamSync.UI.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    [ObservableProperty]
    private ViewModelBase _currentPage;

    private readonly GameListViewModel _gameListViewModel;
    private readonly SettingsViewModel _settingsViewModel;

    public SettingsViewModel Settings => _settingsViewModel;

    private bool _started;
    public void SyncNow() => _gameListViewModel.TraySync();
    public void PauseMonitoring(bool paused) => _gameListViewModel.PauseMonitoring(paused);
    public void ReportTrayError(System.Exception ex) =>
        _gameListViewModel.Logger.LogError("Tray", "Tray unavailable. Closing will exit.", ex);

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
        _gameListViewModel.ConfigureAutomation();
    }

    public MainViewModel()
    {
        var logger = new SyncLogger(writeToDisk: true, post: action => Avalonia.Threading.Dispatcher.UIThread.Post(action));

        var settings = new SettingsStore(AppSettings.GetSettingsFilePath());
        _settingsViewModel = new SettingsViewModel(settings);
        _gameListViewModel = new GameListViewModel(settings, AppSettings.GetAppDataDirectory(), logger);
        _gameListViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GameListViewModel.IsBusy))
                Settings.CanSaveDuringSync = !_gameListViewModel.IsBusy;
        };
        _currentPage = _gameListViewModel;
        _ = _gameListViewModel.LoadAsync();
    }

    public async Task ShutdownAsync()
    {
        try { await _gameListViewModel.ShutdownAsync(); }
        finally { await _gameListViewModel.Logger.DisposeAsync(); }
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
