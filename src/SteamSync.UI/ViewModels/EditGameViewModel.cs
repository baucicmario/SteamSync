using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;

namespace SteamSync.UI.ViewModels;

/// <summary>
/// ViewModel for the Edit Game modal dialog.
/// Allows user to inspect and modify game datapoints (Title, ExePath, StartDir, LaunchArgs, SteamGridDbId, etc.)
/// and dynamically preview the resulting Steam AppID.
/// </summary>
public partial class EditGameViewModel : ViewModelBase
{
    public DetectedGame OriginalGame { get; }

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _platform = string.Empty;

    [ObservableProperty]
    private string? _exePath;

    [ObservableProperty]
    private string? _startDir;

    [ObservableProperty]
    private string? _launchArguments;

    [ObservableProperty]
    private bool _isInstalled;

    [ObservableProperty]
    private bool _isVR;

    [ObservableProperty]
    private string _steamGridDbIdText = string.Empty;

    [ObservableProperty]
    private string _officialSteamAppIdText = string.Empty;

    [ObservableProperty]
    private uint _calculatedSteamAppId;

    [ObservableProperty]
    private bool _artworkCached;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    public IReadOnlyList<string> PlatformPresets { get; } = new[]
    {
        "Custom",
        "GOG Galaxy",
        "Ubisoft Connect",
        "EA App",
        "Battle.net",
        "Rockstar Games",
        "Xbox (Installed)",
        "Epic Games"
    };

    public event Action<bool>? RequestClose;

    public EditGameViewModel(DetectedGame game)
    {
        OriginalGame = game ?? throw new ArgumentNullException(nameof(game));

        _title = game.Title ?? string.Empty;
        _platform = string.IsNullOrWhiteSpace(game.Platform) ? "Custom" : game.Platform;
        _exePath = game.ExePath;
        _startDir = game.StartDir;
        _launchArguments = game.LaunchArguments;
        _isInstalled = game.IsInstalled;
        _isVR = game.IsVR;

        _steamGridDbIdText = (game.ManualMatchId ?? game.SteamGridDbId)?.ToString() ?? "";

        if (game.OfficialSteamAppId.HasValue)
            _officialSteamAppIdText = game.OfficialSteamAppId.Value.ToString();

        RecalculateAppId();
    }

    partial void OnTitleChanged(string value)
    {
        RecalculateAppId();
        if (HasError && !string.IsNullOrWhiteSpace(value))
        {
            HasError = false;
            ErrorMessage = string.Empty;
        }
    }

    partial void OnExePathChanged(string? value)
    {
        RecalculateAppId();
    }

    private void RecalculateAppId()
    {
        var targetExe = ExePath ?? string.Empty;
        var targetTitle = Title ?? string.Empty;

        CalculatedSteamAppId = OriginalGame.SteamAppId != 0 ? OriginalGame.SteamAppId : AppIdGenerator.GenerateShortcutAppId(targetExe, targetTitle);
        ArtworkCached = OriginalGame.ArtworkCached;
    }

    [RelayCommand]
    private void SelectPlatformPreset(string preset)
    {
        if (!string.IsNullOrWhiteSpace(preset))
        {
            Platform = preset;
        }
    }

    [RelayCommand]
    private async Task BrowseExeAsync()
    {
        try
        {
            var storageProvider = GetStorageProvider();
            if (storageProvider == null)
            {
                ErrorMessage = "File picker storage provider unavailable.";
                HasError = true;
                return;
            }

            var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Select Executable for {Title}",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Executable Files (*.exe, *.bat, *.cmd)")
                    {
                        Patterns = new[] { "*.exe", "*.bat", "*.cmd" }
                    },
                    new FilePickerFileType("All Files (*.*)")
                    {
                        Patterns = new[] { "*.*" }
                    }
                }
            });

            if (files != null && files.Count > 0)
            {
                var localPath = files[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    ExePath = localPath;
                    if (string.IsNullOrWhiteSpace(StartDir))
                    {
                        StartDir = Path.GetDirectoryName(localPath);
                    }
                    IsInstalled = true;
                }
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to select executable: {ex.Message}";
            HasError = true;
        }
    }

    [RelayCommand]
    private async Task BrowseStartDirAsync()
    {
        try
        {
            var storageProvider = GetStorageProvider();
            if (storageProvider == null)
            {
                ErrorMessage = "Folder picker storage provider unavailable.";
                HasError = true;
                return;
            }

            var folders = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"Select Working Directory for {Title}",
                AllowMultiple = false
            });

            if (folders != null && folders.Count > 0)
            {
                var localPath = folders[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    StartDir = localPath;
                }
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to select folder: {ex.Message}";
            HasError = true;
        }
    }

    [RelayCommand]
    private void UseExeDirectoryAsStartDir()
    {
        if (!string.IsNullOrWhiteSpace(ExePath))
        {
            var dir = Path.GetDirectoryName(ExePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                StartDir = dir;
            }
        }
    }

    [RelayCommand]
    private void Save()
    {
        if (string.IsNullOrWhiteSpace(Title))
        {
            ErrorMessage = "Game title cannot be empty.";
            HasError = true;
            return;
        }

        var gridText = SteamGridDbIdText.Trim();
        var storeText = OfficialSteamAppIdText.Trim();
        int? grid = int.TryParse(gridText, out var gridId) && gridId > 0 ? gridId : null;
        uint? store = uint.TryParse(storeText, out var storeId) && storeId > 0 ? storeId : null;
        if ((gridText.Length > 0 && grid == null) || (storeText.Length > 0 && store == null))
        {
            ErrorMessage = "Provider IDs must be positive integers or blank.";
            HasError = true;
            return;
        }

        var game = OriginalGame;
        if (game.SourceTitle.Length == 0) game.SourceTitle = game.Title;
        if (game.SourcePlatform.Length == 0) game.SourcePlatform = game.Platform;
        if (game.Title != Title.Trim()) game.ManualTitle = true;
        game.Title = Title.Trim();
        game.Platform = string.IsNullOrWhiteSpace(Platform) ? "Custom" : Platform.Trim();
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (Clean(game.ExePath) != Clean(ExePath) || Clean(game.StartDir) != Clean(StartDir) ||
            Clean(game.LaunchArguments) != Clean(LaunchArguments))
        {
            game.ExePath = Clean(ExePath);
            game.StartDir = Clean(StartDir);
            game.LaunchArguments = Clean(LaunchArguments);
            if (IsInstalled)
            {
                game.ManualLaunch = true;
                game.PlayExeOverride = game.ExePath;
                game.PlayDirOverride = game.StartDir;
                game.PlayArgumentsOverride = game.LaunchArguments;
            }
            else
            {
                game.ManualInstall = true;
                game.InstallExe = game.ExePath;
                game.InstallArguments = game.LaunchArguments;
            }
        }
        game.IsInstalled = IsInstalled;
        if (game.IsVR != IsVR) game.ManualVR = IsVR;
        game.IsVR = IsVR;

        if (store != game.OfficialSteamAppId)
        {
            game.OfficialSteamAppId = store;
            game.StoreChecked = false;
            game.AutoVR = null;
            game.RetryAfterUtc = null;
            if (game.ManualMatchId == null && grid == game.SteamGridDbId) grid = null;
        }
        if (grid != (game.ManualMatchId ?? game.SteamGridDbId))
            game.SetGridMatch(grid);
        game.SteamAppId = CalculatedSteamAppId;

        RequestClose?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel()
    {
        RequestClose?.Invoke(false);
    }

    private static IStorageProvider? GetStorageProvider()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            var active = desktop.Windows.FirstOrDefault(w => w.IsActive) ?? desktop.MainWindow;
            return active?.StorageProvider;
        }
        return null;
    }
}
