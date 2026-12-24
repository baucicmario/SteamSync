using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamSync.Core.Models;
using SteamSync.Core;
using System.ComponentModel;
using SteamSync.Core.Steam;
using SteamSync.Core.Data;
using SteamSync.Core.Logging;
using SteamSync.Core.Utilities;
using System.Threading.Tasks;
using System;
using System.Linq;
using System.IO;
using System.Threading;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using System.Collections.Generic;

namespace SteamSync.UI.ViewModels;

public partial class GameListViewModel : ViewModelBase
{
    private readonly LibraryWorkflow _workflow;
    private readonly SettingsStore _settings;
    private readonly SyncLogger _logger;
    private List<DetectedGame> _all = [];
    private CancellationTokenSource? _active;
    private Task _pending = Task.CompletedTask;
    private readonly Dictionary<int, (int Id, bool Selected, bool? VR)> _unsaved = new();
    private TaskCompletionSource? _finished;
    private bool _bulkEdit;

    [ObservableProperty]
    private ObservableCollection<DetectedGame> _games = new();

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _confirmingClear;

    [ObservableProperty]
    private string _statusMessage = "Ready";

    [ObservableProperty]
    private double _syncProgress;

    [ObservableProperty]
    private bool _isLogPanelVisible = true;

    [ObservableProperty]
    private string _logText = string.Empty;

    [ObservableProperty]
    private string _currentSyncPlatform = string.Empty;

    [ObservableProperty]
    private bool _isSyncingPlatformVisible;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReviewHeader))]
    private string _currentSortColumn = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReviewHeader))]
    private bool _isSortAscending = true;

    [ObservableProperty]
    private bool _includeUninstalledGames;

    [ObservableProperty]
    private bool _prioritiseLaunchers;

    private const string ReviewSort = nameof(DetectedGame.NeedsMatchReview);
    public string ReviewHeader => "Needs match review" +
        (CurrentSortColumn != ReviewSort ? "" : IsSortAscending ? " ↓" : " ↑");

    [ObservableProperty]
    private bool _isReviewPromptVisible;

    public SyncLogger Logger => _logger;

    public GameListViewModel(SettingsStore settings, string directory, SyncLogger logger,
        LibraryWorkflow? workflow = null)
    {
        _settings = settings;
        _logger = logger;
        _workflow = workflow ?? new LibraryWorkflow(directory, logger);
        _includeUninstalledGames = settings.Current.IncludeUninstalledGames;
        _prioritiseLaunchers = settings.Current.PrioritiseLaunchers;
    }

    partial void OnPrioritiseLaunchersChanged(bool value)
    {
        try { _settings.Save(s => s.PrioritiseLaunchers = value); }
        catch (Exception ex)
        {
            _prioritiseLaunchers = _settings.Current.PrioritiseLaunchers;
            OnPropertyChanged(nameof(PrioritiseLaunchers));
            StatusMessage = $"Could not save launcher prioritisation preference. {ex.Message}";
            return;
        }
        if (value && !IsBusy)
            ApplySelectionChanges(() => GamePrioritizer.ResolveSelectedDuplicates(Games, _settings.Current.LauncherPriority));
    }

    partial void OnIncludeUninstalledGamesChanged(bool value)
    {
        Filter();
        try { _settings.Save(s => s.IncludeUninstalledGames = value); }
        catch (Exception ex)
        {
            _includeUninstalledGames = _settings.Current.IncludeUninstalledGames;
            OnPropertyChanged(nameof(IncludeUninstalledGames));
            Filter();
            StatusMessage = $"Could not save uninstalled preference. {ex.Message}";
        }
        EnsureMonitor();
    }

    private void Display(List<DetectedGame> games, bool promptForReview = false)
    {
        foreach (var old in _all) old.PropertyChanged -= GameChanged;
        _all = games;
        foreach (var game in _all) game.PropertyChanged += GameChanged;
        Filter();
        IsReviewPromptVisible = promptForReview && _settings.Current.ShowMatchReviewPrompt &&
            Games.Any(g => g.NeedsMatchReview);
        EnsureMonitor();
    }

    private void Filter()
    {
        Games = new ObservableCollection<DetectedGame>(_all.Where(g =>
            g.IsInstalled || IncludeUninstalledGames && g.IsOwned));
        ApplySort();
    }

    [RelayCommand]
    private void ShowMatchesForReview()
    {
        IsReviewPromptVisible = false;
        CurrentSortColumn = ReviewSort;
        IsSortAscending = true;
        ApplySort();
    }

    [RelayCommand]
    private async Task DisableReviewPromptAsync()
    {
        IsReviewPromptVisible = false;
        await RunAsync("Saving reminder preference…", async ct =>
        {
            await Task.Run(() => _settings.Save(s => s.ShowMatchReviewPrompt = false), ct);
            StatusMessage = "Match reminders are off. You can turn them back on in Settings.";
        });
    }

    private void GameChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_bulkEdit || sender is not DetectedGame game) return;
        if (args.PropertyName == nameof(game.IsVR)) game.ManualVR = game.IsVR;
        else if (args.PropertyName != nameof(game.IsSelected)) return;
        SavePreferences([game]);
    }

    private void SavePreferences(IEnumerable<DetectedGame> games)
    {
        foreach (var game in games)
            _unsaved[game.Id] = (game.Id, game.IsSelected, game.ManualVR);
        EnsureMonitor();
        if (_pending.IsCompleted) _ = ReportSaveErrorAsync(_pending = FlushPreferencesAsync());
    }

    // Only the UI thread touches the queue. Failed writes leave the latest values available for retry.
    private async Task FlushPreferencesAsync()
    {
        while (_unsaved.Count != 0)
        {
            var rows = _unsaved.Values.ToArray();
            await Task.Run(() =>
            {
                using var db = _workflow.OpenDatabase();
                new GameRepository(db).SavePreferences(rows);
            });
            foreach (var row in rows)
                if (_unsaved.TryGetValue(row.Id, out var current) && current == row) _unsaved.Remove(row.Id);
        }
    }

    private Task PendingPreferences()
    {
        if (_pending.IsFaulted) _pending = FlushPreferencesAsync();
        return _pending;
    }

    private async Task ReportSaveErrorAsync(Task write)
    {
        try { await write; }
        catch (Exception ex)
        {
            StatusMessage = $"Could not save selection. {ex.Message}";
            _logger.LogError("Library", "Could not save preferences", ex);
        }
    }

    public async Task ShutdownAsync()
    {
        _closing = true;
        StopMonitor();
        _schedule?.Cancel();
        _active?.Cancel();
        await _loop;
        if (_finished != null) await _finished.Task;
        await ReportSaveErrorAsync(PendingPreferences());
    }

    [RelayCommand]
    private void Cancel() => _active?.Cancel();

    private async Task RunAsync(string status, Func<CancellationToken, Task> work)
    {
        if (IsBusy) return;
        ConfirmingClear = false;
        using var operation = new CancellationTokenSource();
        _active = operation;
        _finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IsBusy = true;
        SyncProgress = 0;
        StatusMessage = status;
        try
        {
            await PendingPreferences();
            await work(operation.Token);
            SyncProgress = 100;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusMessage = "Cancelled. Completed work is saved.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{status} {ex.Message}";
            _logger.LogError("Library", status, ex);
        }
        finally
        {
            _active = null;
            IsBusy = false;
            IsSyncingPlatformVisible = false;
            _finished.TrySetResult();
            _finished = null;
        }
    }

    public Task LoadAsync() => RunAsync("Loading library…", async ct =>
    {
        Display(await Task.Run(_workflow.Load, ct), promptForReview: true);
        StatusMessage = _settings.LoadError ?? (_settings.Current.SelectedProfiles is { Count: > 0 }
            ? $"Loaded {Games.Count} games." : "Choose Steam profiles in Settings before syncing.");
    });

    [RelayCommand]
    private Task DetectGamesAsync() => DetectAsync(false);

    [RelayCommand]
    private Task FullRescanAsync() => DetectAsync(true);

    private Task DetectAsync(bool full) => RunAsync("Detecting games…", async ct =>
    {
        var settings = _settings.Current;
        var progress = new Progress<(string name, int count)>(p =>
        {
            if (_active?.Token == ct && SyncProgress == 0) StatusMessage = $"{p.name} found {p.count} games.";
        });
        var local = await Task.Run(() => _workflow.DiscoverAsync(settings, full, progress, ct), ct);
        Display(local);
        SyncProgress = 50;
        var live = await Task.Run(() => _workflow.TryAddDetectedAsync(settings, ct), ct);
        if (live != null) _waitingForExit = true;
        StatusMessage = (live ?? $"Loaded {Games.Count} games.") + " Checking matches and VR…";
        var failures = await Task.Run(() => _workflow.EnrichAsync(settings, ct), ct);
        var artwork = await Task.Run(() => _workflow.SyncLiveArtworkAsync(settings, ct, enrich: false), ct);
        Display(await Task.Run(_workflow.Load, ct), promptForReview: true);
        var metadata = failures == 0 ? "" : $" {failures} metadata requests failed. Check Logs.";
        var artworkNote = artwork == null ? "" : $" {artwork}";
        StatusMessage = live != null
            ? $"{live}{artworkNote}{metadata}"
            : failures == 0 ? $"Detection complete. {Games.Count} games.{artworkNote}"
                : $"Loaded {Games.Count} games.{artworkNote}{metadata}";
    });

    [RelayCommand]
    private Task SyncToSteamAsync() => PerformSync(false);

    [RelayCommand]
    private Task ForceSyncAsync() => PerformSync(true);

    [RelayCommand]
    private Task RetryArtworkAsync(DetectedGame? game)
    {
        if (game == null) return Task.CompletedTask;
        var id = game.Id;
        return RunAsync("Retrying live artwork...", async ct =>
        {
            var settings = _settings.Current;
            var result = await Task.Run(() => _workflow.SyncAsync(settings, false, ct, replayGameId: id), ct);
            StatusMessage = result.HasErrors ? result.Errors[0] :
                _workflow.LiveArtworkPending > 0 ? $"Steam accepted {_workflow.LiveArtworkAccepted}. {_workflow.LiveArtworkPending} pending. Check Logs." :
                _workflow.LiveArtworkAccepted > 0 ? $"Steam accepted {_workflow.LiveArtworkAccepted} artwork updates." :
                "No matching managed artwork for this game in the active profile. Check selection and sync first.";
        });
    }

    private Task PerformSync(bool force) => RunAsync("Syncing...",
        ct => SyncAsync(_settings.Current, force, ct));

    private async Task SyncAsync(AppSettings settings, bool force, CancellationToken ct,
        IReadOnlyCollection<string>? completedSources = null)
    {
        var progress = new Progress<string>(message =>
        {
            if (_active?.Token != ct) return;
            StatusMessage = message;
            SyncProgress = Math.Min(90, SyncProgress + 30);
        });
        var result = await Task.Run(() => _workflow.SyncAsync(settings, force, ct, progress, completedSources), ct);
        Display(await Task.Run(_workflow.Load, ct), promptForReview: completedSources == null || IsReviewPromptVisible);
        _waitingForExit = result.ShortcutsDeferred;
        if (_waitingForExit)
        {
            var shortcut = !string.IsNullOrWhiteSpace(result.LiveShortcutMessage)
                ? result.LiveShortcutMessage
                : settings.UseLiveArtwork ? ""
                : settings.AutoSyncEnabled ? "Shortcuts pending until exit." : "Sync again after exit.";
            StatusMessage = result.HasErrors ? result.Errors[0] :
                ((shortcut.Length == 0 ? "Steam open." : shortcut) + $" {_workflow.GridWrites} artwork files updated. " +
                (_workflow.LiveArtworkAccepted > 0 ? $"Steam accepted {_workflow.LiveArtworkAccepted} live updates. " : "Steam may cache images. ") +
                (_workflow.LiveArtworkPending > 0 ? $"{_workflow.LiveArtworkPending} pending repaint." : "")).TrimEnd();
            return;
        }
        if (!result.HasErrors)
        {
            _lastSuccess = DateTime.Now;
            UpdateAutomationStatus();
        }
        StatusMessage = result.HasErrors ? result.Errors[0] :
            $"Added {result.ShortcutsAdded}, updated {result.ShortcutsUpdated}, removed {result.ShortcutsRemoved}. " +
            (result.Messages.Count == 0 ? "Sync complete." : $"{result.Messages.Count} warnings. Check Logs.");
    }

    private void ApplySelectionChanges(Func<List<DetectedGame>> select)
    {
        if (IsBusy) return;
        List<DetectedGame> changed;
        _bulkEdit = true;
        try { changed = select(); }
        finally { _bulkEdit = false; }
        if (changed.Count != 0) SavePreferences(changed);
        if (CurrentSortColumn == "Selected") ApplySort();
    }

    private void SetSelection(bool selected) => ApplySelectionChanges(() =>
    {
        var changed = Games.Where(game => game.IsSelected != selected).ToList();
        foreach (var game in changed) game.IsSelected = selected;
        return changed;
    });

    [RelayCommand]
    private void SelectAll()
    {
        if (PrioritiseLaunchers)
            ApplySelectionChanges(() => GamePrioritizer.ApplySelectAll(Games, _settings.Current.LauncherPriority));
        else
            SetSelection(true);
    }

    [RelayCommand]
    private void DeselectAll() => SetSelection(false);

    [RelayCommand]
    private void Sort(string column)
    {
        if (CurrentSortColumn == column)
        {
            IsSortAscending = !IsSortAscending;
        }
        else
        {
            CurrentSortColumn = column;
            IsSortAscending = true;
        }

        ApplySort();
    }

    private void ApplySort()
    {
        if (Games == null || !Games.Any()) return;

        IEnumerable<DetectedGame> sorted = Games;

        switch (CurrentSortColumn)
        {
            case ReviewSort:
                sorted = Games.OrderByDescending(g => g.NeedsMatchReview == IsSortAscending).ThenBy(g => g.Title);
                break;
            case "Platform":
                sorted = IsSortAscending ? Games.OrderBy(g => g.Platform).ThenBy(g => g.Title) : Games.OrderByDescending(g => g.Platform).ThenBy(g => g.Title);
                break;
            case "Title":
                sorted = IsSortAscending ? Games.OrderBy(g => g.Title) : Games.OrderByDescending(g => g.Title);
                break;
            case "Installed":
                sorted = IsSortAscending ? Games.OrderByDescending(g => g.IsInstalled).ThenBy(g => g.Title) : Games.OrderBy(g => g.IsInstalled).ThenBy(g => g.Title);
                break;
            case "Artwork":
                sorted = IsSortAscending ? Games.OrderByDescending(g => g.ArtworkCached).ThenBy(g => g.Title) : Games.OrderBy(g => g.ArtworkCached).ThenBy(g => g.Title);
                break;
            case "VR":
                sorted = IsSortAscending ? Games.OrderByDescending(g => g.IsVR).ThenBy(g => g.Title) : Games.OrderBy(g => g.IsVR).ThenBy(g => g.Title);
                break;
            case "AppID":
                sorted = IsSortAscending ? Games.OrderBy(g => g.SteamAppId).ThenBy(g => g.Title) : Games.OrderByDescending(g => g.SteamAppId).ThenBy(g => g.Title);
                break;
            case "Selected":
                sorted = IsSortAscending ? Games.OrderByDescending(g => g.IsSelected).ThenBy(g => g.Title) : Games.OrderBy(g => g.IsSelected).ThenBy(g => g.Title);
                break;
        }

        if (!string.IsNullOrEmpty(CurrentSortColumn))
        {
            Games = new ObservableCollection<DetectedGame>(sorted.ToList());
        }
    }

    [RelayCommand]
    private async Task CopyLogsAsync()
    {
        try
        {
            // Avalonia 11: clipboard is accessed via TopLevel
            var topLevel = Avalonia.Application.Current?.ApplicationLifetime is 
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
                ? desktop.MainWindow : null;
            if (topLevel != null)
            {
                var clipboard = topLevel.Clipboard;
                if (clipboard != null)
                {
                    await clipboard.SetTextAsync(_logger.FullLogText);
                    StatusMessage = "Logs copied to clipboard!";
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to copy logs: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _logger.Clear();
    }

    [RelayCommand]
    private void ToggleLogPanel()
    {
        IsLogPanelVisible = !IsLogPanelVisible;
    }

    [RelayCommand]
    private async Task FixMatchAsync(DetectedGame? game)
    {
        if (game == null || IsBusy) return;
        var desktop = Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
        if (desktop?.MainWindow == null) return;
        _editing = true;
        try
        {
            await using var vm = new FixMatchViewModel(game, _workflow.CreateMediaService(_settings.Current));
            var dialog = new Views.FixMatchWindow { DataContext = vm };
            vm.RequestClose += result => dialog.Close(result);
            if (game.IsInstalled && game.ExePath != null) _ = vm.LoadEvidenceAsync(game.ExePath);
            if (!await dialog.ShowDialog<bool>(desktop.MainWindow)) return;

            await RunAsync("Saving match…", async ct =>
            {
                var id = game.Id;
                var source = game.SourceId;
                var platform = game.SourcePlatform;
                var choice = vm.Choice;
                await Task.Run(() => _workflow.ChangeMatch(id, platform, source, choice), ct);
                Display(await Task.Run(_workflow.Load));
                StatusMessage = choice.HasValue
                    ? $"Confirmed Grid #{choice} for {game.Title}. Sync to update managed artwork."
                    : $"Reset {game.Title}. The next detection or sync will retry automatic matching.";
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not fix match. {ex.Message}";
            _logger.LogError("Match", "Could not fix match", ex);
        }
        finally { _editing = false; }
    }

    [RelayCommand]
    public async Task EditGameAsync(DetectedGame? game)
    {
        if (game == null || IsBusy) return;

        _editing = true;
        try
        {
            var desktop = Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
            var parentWindow = desktop?.Windows.FirstOrDefault(w => w.IsActive) ?? desktop?.MainWindow;

            var editVm = new EditGameViewModel(game);
            var editWindow = new Views.EditGameWindow
            {
                DataContext = editVm
            };

            bool saved = false;
            if (parentWindow != null)
            {
                saved = await editWindow.ShowDialog<bool>(parentWindow);
            }
            else
            {
                editWindow.Show();
            }

            if (saved)
            {
                await SaveEditAsync(game, retryArtwork: true);
                _logger.Log("UI", $"Saved edits for '{game.Title}' (AppID: {game.SteamAppId}, Exe: {game.ExePath})");
                StatusMessage = $"Updated '{game.Title}' successfully.";
                ApplySort();
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error editing game: {ex.Message}";
            _logger.LogError("UI", "Error editing game", ex);
        }
        finally { _editing = false; }
    }

    [RelayCommand]
    public async Task BrowseExeForGameAsync(DetectedGame? game)
    {
        if (game == null || IsBusy) return;

        _editing = true;
        try
        {
            var desktop = Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
            var parentWindow = desktop?.Windows.FirstOrDefault(w => w.IsActive) ?? desktop?.MainWindow;
            if (parentWindow?.StorageProvider == null) return;

            var files = await parentWindow.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = $"Select Executable for {game.Title}",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType("Executable Files (*.exe, *.bat, *.cmd)")
                    {
                        Patterns = new[] { "*.exe", "*.bat", "*.cmd" }
                    },
                    new Avalonia.Platform.Storage.FilePickerFileType("All Files (*.*)")
                    {
                        Patterns = new[] { "*.*" }
                    }
                }
            });

            if (files != null && files.Count > 0)
            {
                var localPath = files[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
                {
                    game.ExePath = localPath;
                    if (string.IsNullOrWhiteSpace(game.StartDir) || !Directory.Exists(game.StartDir))
                    {
                        game.StartDir = Path.GetDirectoryName(localPath);
                    }
                    game.IsInstalled = true;
                    game.ManualLaunch = true;
                    game.PlayExeOverride = game.ExePath;
                    game.PlayDirOverride = game.StartDir;
                    game.PlayArgumentsOverride = game.LaunchArguments;
                    await SaveEditAsync(game);

                    StatusMessage = $"Updated executable for '{game.Title}'";
                    _logger.Log("UI", $"Updated executable for '{game.Title}' -> {localPath} (AppID: {game.SteamAppId})");
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to browse executable: {ex.Message}";
            _logger.LogError("UI", "Failed to browse executable", ex);
        }
        finally { _editing = false; }
    }

    [RelayCommand]
    private void OpenContainingFolder(DetectedGame? game)
    {
        if (game == null || IsBusy) return;
        try
        {
            string? targetDir = null;
            if (!string.IsNullOrWhiteSpace(game.StartDir) && Directory.Exists(game.StartDir))
            {
                targetDir = game.StartDir;
            }
            else if (!string.IsNullOrWhiteSpace(game.ExePath))
            {
                var exeDir = Path.GetDirectoryName(game.ExePath);
                if (!string.IsNullOrWhiteSpace(exeDir) && Directory.Exists(exeDir))
                {
                    targetDir = exeDir;
                }
            }

            if (!string.IsNullOrWhiteSpace(targetDir))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = targetDir,
                    UseShellExecute = true
                });
                _logger.Log("UI", $"Opened folder: {targetDir}");
            }
            else
            {
                StatusMessage = "Directory does not exist on disk.";
                _logger.Log("UI", $"Directory not found for '{game.Title}'");
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to open folder: {ex.Message}";
            _logger.LogError("UI", "Failed to open folder", ex);
        }
    }

    [RelayCommand]
    private void OpenExeLocation(DetectedGame? game)
    {
        if (game == null || IsBusy) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(game.ExePath) && File.Exists(game.ExePath))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{game.ExePath}\"",
                    UseShellExecute = true
                });
                _logger.Log("UI", $"Located executable: {game.ExePath}");
            }
            else
            {
                StatusMessage = "Executable file not found on disk.";
                _logger.Log("UI", $"Executable not found: {game.ExePath}");
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to locate executable: {ex.Message}";
            _logger.LogError("UI", "Failed to locate executable", ex);
        }
    }

    private async Task SaveEditAsync(DetectedGame game, bool retryArtwork = false)
    {
        _finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IsBusy = true;
        try
        {
            await PendingPreferences();
            await Task.Run(() =>
            {
                using var db = _workflow.OpenDatabase();
                new GameRepository(db).Update(game);
                if (retryArtwork) _workflow.RetryManualArtwork(game.ManualMatchId);
            });
            Filter();
        }
        finally
        {
            IsBusy = false;
            _finished.TrySetResult();
            _finished = null;
        }
    }

    [RelayCommand]
    private Task DeleteGameAsync(DetectedGame? game) => RunAsync("Deleting game…", async ct =>
    {
        if (game == null) return;
        await Task.Run(() =>
        {
            using var db = _workflow.OpenDatabase();
            new GameRepository(db).Delete(game.Id);
        }, ct);
        game.PropertyChanged -= GameChanged;
        _all.Remove(game);
        Games.Remove(game);
        StatusMessage = $"Deleted '{game.Title}' from database.";
    });

    [RelayCommand]
    private void ClearDatabase() => ConfirmingClear = !IsBusy;

    [RelayCommand]
    private void CancelClear() => ConfirmingClear = false;

    [RelayCommand]
    private Task ConfirmClearAsync() => ConfirmingClear ? RunAsync("Clearing library…", async ct =>
    {
        await Task.Run(() =>
        {
            using var db = _workflow.OpenDatabase();
            new GameRepository(db).ClearAll();
        }, ct);
        Display([]);
        StatusMessage = "Database cleared.";
    }) : Task.CompletedTask;
}
