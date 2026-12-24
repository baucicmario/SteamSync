using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SteamSync.Core.Detection;
using SteamSync.Core.Models;

namespace SteamSync.UI.ViewModels;

public partial class GameListViewModel
{
    private CancellationTokenSource? _schedule;
    private Task _loop = Task.CompletedTask;
    private bool _editing, _closing, _waitingForExit, _automationStarted;
    private DateTime? _lastSuccess;
    private bool _paused;
    private InventoryMonitor? _monitor;
    private string _monitorKey = "";
    internal bool WatchChanges { get; set; }
    internal string MonitorKey => _monitorKey;

    public void PauseMonitoring(bool paused)
    {
        _paused = paused;
        ConfigureAutomation();
    }

    internal void TraySync()
    {
        if (!_closing && !_editing && !ConfirmingClear && !IsBusy)
            _ = PerformSync(false);
    }

    [ObservableProperty]
    private string _automationStatus = "Auto sync off";

    private void UpdateAutomationStatus()
    {
        var settings = _settings.Current;
        var mode = _paused ? "Monitoring paused" : settings.AutoSyncEnabled
            ? $"Auto sync every {Math.Clamp(settings.AutoSyncMinutes, 2, 1440)} min"
            : "Auto sync off";
        AutomationStatus = _lastSuccess is { } time
            ? $"{mode}  |  Last successful sync {time:g}"
            : $"{mode}  |  No successful sync this session";
    }

    private static string[] GetPendingInstallSources(IEnumerable<DetectedGame> games, AppSettings settings)
    {
        var sources = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            if (!game.IsSelected || game.IsInstalled && !game.IsInstalling) continue;
            if (!game.IsInstalling && !(settings.IncludeUninstalledGames && game.IsOwned)) continue;
            var platform = string.IsNullOrEmpty(game.SourcePlatform) ? game.Platform : game.SourcePlatform;
            bool enabled = platform switch
            {
                "Epic" => settings.DetectEpic,
                "GOG" => settings.DetectGog,
                "Ubisoft" => settings.DetectUbisoft,
                "EA" => settings.DetectEa,
                "BattleNet" => settings.DetectBattleNet,
                "Rockstar" => settings.DetectRockstar,
                _ => false
            };
            if (enabled) sources.Add(platform);
        }
        return [.. sources];
    }

    private void StopMonitor()
    {
        _monitor?.Dispose();
        _monitor = null;
        _monitorKey = "";
    }

    private void EnsureMonitor()
    {
        if (_closing || !_automationStarted || _paused)
        {
            StopMonitor();
            return;
        }
        var settings = _settings.Current;
        string[]? onlySources;
        string key;
        if (settings.AutoSyncEnabled && WatchChanges)
        {
            onlySources = null;
            key = "all:" + string.Join('|',
                settings.DetectEpic ? "Epic" : "", settings.DetectGog ? "GOG" : "",
                settings.DetectUbisoft ? "Ubisoft" : "", settings.DetectEa ? "EA" : "",
                settings.DetectBattleNet ? "BattleNet" : "", settings.DetectRockstar ? "Rockstar" : "",
                string.Join(';', settings.CustomScanDirectories.OrderBy(d => d, StringComparer.OrdinalIgnoreCase)));
        }
        else
        {
            var pending = GetPendingInstallSources(_all, settings);
            if (pending.Length == 0)
            {
                StopMonitor();
                return;
            }
            onlySources = pending;
            key = "pending:" + string.Join(',', pending);
        }
        if (_monitor != null && _monitorKey == key) return;
        StopMonitor();
        _monitorKey = key;
        InventoryMonitor? created = null;
        created = new InventoryMonitor(settings, _logger, batch =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_closing || _monitor != created) return;
                if (IsBusy || _editing || ConfirmingClear)
                {
                    created!.Retry(batch);
                    return;
                }
                // Live additions/replacements enrich and apply artwork for changed shortcuts only.
                _ = RunAsync("Updating changed sources...", async ct =>
                {
                    var current = _settings.Current;
                    var local = await Task.Run(() => _workflow.DiscoverAsync(current, false, null, ct,
                        InventoryMonitor.CreateDetection(current, _logger, batch)), ct);
                    Display(local, promptForReview: IsReviewPromptVisible);
                    var live = await Task.Run(() => _workflow.TryAddDetectedAsync(current, ct), ct);
                    if (live != null) _waitingForExit = true;
                    var artwork = await Task.Run(() => _workflow.SyncLiveArtworkAsync(current, ct, enrich: true), ct);
                    if (artwork != null) Display(await Task.Run(_workflow.Load, ct), promptForReview: IsReviewPromptVisible);
                    StatusMessage = live != null
                        ? (artwork == null ? live : $"{live} {artwork}")
                        : current.AutoSyncEnabled
                            ? "Library updated. Steam sync follows the regular schedule."
                            : "Library updated. Sync to Steam to apply shortcut changes.";
                });
            }), onlySources);
        _monitor = created;
    }

    // Settings changes and commands run on the UI dispatcher. Only the delay and
    // detached workflow run off-thread. Count intervals from completion, never queue ticks.
    public void ConfigureAutomation()
    {
        if (_closing) return;
        _automationStarted = true;
        _schedule?.Cancel();
        _schedule = null;
        UpdateAutomationStatus();
        EnsureMonitor();
        if (_paused || !_settings.Current.AutoSyncEnabled) return;
        _schedule = new CancellationTokenSource();
        _loop = ScheduleAsync(_schedule);
    }

    private async Task ScheduleAsync(CancellationTokenSource schedule)
    {
        using (schedule)
        {
            var token = schedule.Token;
            var interval = TimeSpan.FromMinutes(Math.Clamp(_settings.Current.AutoSyncMinutes, 2, 1440));
            var delay = TimeSpan.FromSeconds(10);
            try
            {
                while (true)
                {
                    await WaitForNextCheckAsync(delay, token);
                    token.ThrowIfCancellationRequested();
                    if (IsBusy || _editing || ConfirmingClear)
                    {
                        delay = TimeSpan.FromSeconds(30);
                        continue;
                    }
                    await RunAutomaticAsync();
                    delay = interval;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (_schedule == schedule) _schedule = null;
            }
        }
    }

    // Check only process state while waiting. Keep the normal scan deadline even
    // when Steam stays open so installation and artwork updates keep flowing.
    private async Task WaitForNextCheckAsync(TimeSpan delay, CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var poll = TimeSpan.FromSeconds(10);
        while (started.Elapsed < delay)
        {
            var remaining = delay - started.Elapsed;
            if (remaining <= TimeSpan.Zero) return;
            await Task.Delay(remaining < poll ? remaining : poll, token);
            if (!_waitingForExit || IsBusy || _editing || ConfirmingClear) continue;
            try
            {
                var settings = _settings.Current;
                if (!await Task.Run(() => _workflow.IsSteamRunning(settings), token)) return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Automation", "Steam state unavailable. Retrying at next scan.", ex);
                _waitingForExit = false;
            }
        }
    }

    public Task RunAutomaticAsync(GameDetectionService? detection = null)
    {
        var settings = _settings.Current;
        if (_closing || _paused || !settings.AutoSyncEnabled || _editing || ConfirmingClear)
            return Task.CompletedTask;

        return RunAsync("Checking for game changes...", async ct =>
        {
            var local = await Task.Run(() => _workflow.DiscoverAsync(settings, false, null, ct, detection), ct);
            Display(local, promptForReview: IsReviewPromptVisible);
            SyncProgress = 25;
            if (settings.SelectedProfiles is not { Count: > 0 })
            {
                StatusMessage = "Discovery complete. Select Steam profiles in Settings to sync.";
                return;
            }
            await SyncAsync(settings, force: false, ct, _workflow.CompletedSources);
        });
    }
}
