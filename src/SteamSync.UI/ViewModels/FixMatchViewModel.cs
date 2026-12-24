using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamSync.Core.Artwork;
using SteamSync.Core.Models;

namespace SteamSync.UI.ViewModels;

public partial class FixMatchViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly MediaService _media;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<int, byte[]?> _previews = new();
    private CancellationTokenSource? _preview;
    private Task _loading = Task.CompletedTask;
    private readonly int? _currentId;
    public string Title { get; }
    public string Platform { get; }
    public string SourceId { get; }
    public string SourceTitle { get; }
    public string CurrentMatch { get; }
    public event Action<bool>? RequestClose;
    public int? Choice { get; private set; }

    [ObservableProperty] private string _query;
    [ObservableProperty] private string _evidence;
    [ObservableProperty] private string _status = "Search for a title or a SteamGridDB #ID.";
    [ObservableProperty] private string _coverStatus = "Select a candidate to preview its cover.";
    [ObservableProperty] private Bitmap? _cover;
    [ObservableProperty] private IReadOnlyList<MatchCandidate> _candidates = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanApply))] private MatchCandidate? _selected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanApply))] private bool _isBusy;
    public bool CanApply => Selected != null && !IsBusy;

    public FixMatchViewModel(DetectedGame game, MediaService media)
    {
        _media = media;
        Title = game.Title;
        Platform = game.SourcePlatform.Length == 0 ? game.Platform : game.SourcePlatform;
        SourceId = game.SourceId;
        SourceTitle = string.IsNullOrWhiteSpace(game.SourceTitle) ? game.Title : game.SourceTitle;
        _query = SourceTitle;
        _evidence = Path.GetFileName(game.ExePath) ?? "No local executable";
        _currentId = game.ManualMatchId ?? game.SteamGridDbId;
        string kind = game.ManualMatchId.HasValue ? "Manual" : game.NeedsMatchReview ? "Suggested" : "Automatic";
        var grid = _currentId == null ? "Unmatched" : $"{kind} Grid #{_currentId}";
        CurrentMatch = $"{grid} · Steam {game.OfficialSteamAppId?.ToString() ?? "unknown"} · Shortcut {game.SteamAppId}";
    }

    public Task OpenAsync() => SearchCommand.ExecuteAsync(null);

    public async Task LoadEvidenceAsync(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var details = await Task.Run(() =>
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var files = new DirectoryInfo(Path.GetDirectoryName(path)!).EnumerateFiles()
                    .Where(f => f.Extension is ".pak" or ".ini" or ".uproject" or ".dll")
                    .Take(3).Select(f => f.Name);
                return string.Join(" · ", new[] { Path.GetFileName(path), info.ProductName, info.CompanyName }
                    .Concat(files).Where(field => !string.IsNullOrWhiteSpace(field)));
            });
            if (!_lifetime.IsCancellationRequested) Evidence = details;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception) { Evidence = Path.GetFileName(path) + " · Details unavailable"; }
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (string.IsNullOrWhiteSpace(Query)) { Status = "Enter a title or #ID."; return; }
        IsBusy = true;
        Selected = null;
        Candidates = [];
        Status = "Searching SteamGridDB…";
        IReadOnlyList<MatchCandidate> results = [];
        try
        {
            results = await _media.SearchMatchesAsync(Query, SourceTitle, _lifetime.Token);
            // A saved edition can be absent from autocomplete. Keep it available for confirmation.
            if (Query == SourceTitle && _currentId is int id && results.All(c => c.Id != id))
            {
                var current = await _media.SearchMatchesAsync($"#{id}", SourceTitle, _lifetime.Token);
                results = [.. current, .. results];
            }
            _lifetime.Token.ThrowIfCancellationRequested();
            Status = results.Count == 0 ? "No results. Try a shorter title or #ID."
                : "Check the edition and year, then confirm the match.";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception ex) { Status = $"Search failed. {ex.Message}"; }
        finally { IsBusy = false; }

        if (_lifetime.IsCancellationRequested) return;
        if (Query == SourceTitle && _currentId is int saved && results.All(c => c.Id != saved))
        {
            var unavailable = new MatchCandidate(saved, $"Saved Grid #{saved}", null, "Listing unavailable");
            results = [unavailable, .. results];
        }
        Candidates = results;
        Selected = Candidates.FirstOrDefault(c => c.Id == _currentId) ?? Candidates.FirstOrDefault();
    }

    partial void OnSelectedChanged(MatchCandidate? value)
    {
        _preview?.Cancel();
        var old = Cover;
        Cover = null;
        old?.Dispose();
        CoverStatus = value == null ? "Select a candidate to preview its cover." : "Loading cover…";
        if (value == null) return;
        _preview = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _loading = PreviewAsync(value.Id, _preview, _loading);
    }

    private async Task PreviewAsync(int id, CancellationTokenSource request, Task previous)
    {
        var token = request.Token;
        try
        {
            await previous;
            await Task.Delay(180, token);
            if (!_previews.TryGetValue(id, out var png))
            {
                png = await Task.Run(() => _media.GetCoverPreviewAsync(id, token), token);
                token.ThrowIfCancellationRequested();
                if (_previews.Count >= 12) _previews.Clear();
                _previews[id] = png;
            }
            if (png != null)
            {
                using var data = new MemoryStream(png);
                Cover = new Bitmap(data);
            }
            CoverStatus = png == null ? "No portrait available." : "SteamGridDB portrait";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) CoverStatus = "Preview unavailable. You can still match."; }
        finally
        {
            if (_preview == request) _preview = null;
            request.Dispose();
        }
    }

    [RelayCommand]
    private void Apply()
    {
        if (Selected == null || IsBusy) return;
        Choice = Selected.Id;
        RequestClose?.Invoke(true);
    }

    [RelayCommand]
    private void Reset()
    {
        Choice = null;
        RequestClose?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(false);

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        if (SearchCommand.ExecutionTask != null) await SearchCommand.ExecutionTask;
        await _loading;
        Cover?.Dispose();
        _media.Dispose();
        _lifetime.Dispose();
    }
}
