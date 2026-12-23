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

    public MainViewModel()
    {
        // Create the centralized logger with Avalonia UI dispatcher
        SyncLogger? loggerRef = null;
        loggerRef = new SyncLogger(line =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (loggerRef != null)
                {
                    loggerRef.LogLines.Add(line);
                    if (loggerRef.LogLines.Count > 300)
                    {
                        loggerRef.LogLines.RemoveAt(0);
                    }
                }
            });
        });
        var logger = loggerRef;

        var settings = new SettingsStore(AppSettings.GetSettingsFilePath());
        _settingsViewModel = new SettingsViewModel(settings);
        _gameListViewModel = new GameListViewModel(settings, AppSettings.GetAppDataDirectory(), logger);
        _currentPage = _gameListViewModel;
        _ = _gameListViewModel.LoadAsync();
    }

    public Task ShutdownAsync() => _gameListViewModel.ShutdownAsync();

    [RelayCommand]
    private void NavigateToGames() => CurrentPage = _gameListViewModel;

    [RelayCommand]
    private async Task NavigateToSettingsAsync()
    {
        CurrentPage = _settingsViewModel;
        await _settingsViewModel.RefreshProfilesAsync();
    }
}
