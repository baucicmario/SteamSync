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

    [ObservableProperty]
    private string _automationStatus = "Auto sync off";

    private void UpdateAutomationStatus()
    {
        var settings = _settings.Current;
        var mode = settings.AutoSyncEnabled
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
        _schedule = null;
        UpdateAutomationStatus();
        if (!_settings.Current.AutoSyncEnabled) return;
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
        if (_closing || !settings.AutoSyncEnabled || _editing || ConfirmingClear)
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
