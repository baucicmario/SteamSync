using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SteamSync.Core.Detection;

namespace SteamSync.UI.ViewModels;

public partial class GameListViewModel
{
    private CancellationTokenSource? _schedule;
    private Task _loop = Task.CompletedTask;
    private bool _editing, _closing, _waitingForExit;
    private DateTime? _lastSuccess;
    private bool _paused;
    private InventoryMonitor? _monitor;
    internal bool WatchChanges { get; set; }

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

    // Settings changes and commands run on the UI dispatcher. Only the delay and
    // detached workflow run off-thread. Count intervals from completion, never queue ticks.
    public void ConfigureAutomation()
    {
        if (_closing) return;
        _schedule?.Cancel();
        _monitor?.Dispose();
        _monitor = null;
        _schedule = null;
        UpdateAutomationStatus();
        if (_paused || !_settings.Current.AutoSyncEnabled) return;
        _schedule = new CancellationTokenSource();
        _loop = ScheduleAsync(_schedule);
        if (WatchChanges)
        {
            var schedule = _schedule;
            _monitor = new InventoryMonitor(_settings.Current, _logger, batch =>
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_closing || schedule != _schedule || _monitor == null) return;
                    if (IsBusy || _editing || ConfirmingClear)
                    {
                        _monitor.Retry(batch);
                        return;
                    }
                    // Live additions enrich and apply artwork for newly added shortcuts only.
                    _ = RunAsync("Updating changed sources...", async ct =>
                    {
                        var settings = _settings.Current;
                        var local = await Task.Run(() => _workflow.DiscoverAsync(settings, false, null, ct,
                            InventoryMonitor.CreateDetection(settings, _logger, batch)), ct);
                        Display(local, promptForReview: IsReviewPromptVisible);
                        var live = await Task.Run(() => _workflow.TryAddDetectedAsync(settings, ct), ct);
                        if (live != null) _waitingForExit = true;
                        var artwork = await Task.Run(() => _workflow.SyncLiveArtworkAsync(settings, ct, enrich: true), ct);
                        if (artwork != null) Display(await Task.Run(_workflow.Load, ct), promptForReview: IsReviewPromptVisible);
                        StatusMessage = live != null
                            ? (artwork == null ? live : $"{live} {artwork}")
                            : "Library updated. Steam sync follows the regular schedule.";
                    });
                }));
        }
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
