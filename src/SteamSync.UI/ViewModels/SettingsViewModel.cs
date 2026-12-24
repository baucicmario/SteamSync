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
    public ObservableCollection<SteamProfileChoice> Profiles { get; } = new();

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
        DetectEpic = settings.DetectEpic;
        DetectGog = settings.DetectGog;
        DetectUbisoft = settings.DetectUbisoft;
        DetectEa = settings.DetectEa;
        DetectBattleNet = settings.DetectBattleNet;
        DetectRockstar = settings.DetectRockstar;
        DetectXbox = settings.DetectXbox;
        CustomScanDirectories = new(settings.CustomScanDirectories);
        StatusMessage = store.LoadError ?? "";
    }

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

    [RelayCommand]
    private void SaveSettings()
    {
        try
        {
            _store.Save(settings =>
            {
                settings.SteamGridDbApiKey = SteamGridDbApiKey.Trim();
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
            });
            _pendingReviewPrompt = null;
            StatusMessage = "Settings saved successfully.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error saving settings: {ex.Message}";
        }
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
