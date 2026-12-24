using System.Diagnostics;
using System.Text.Json;
using SteamSync.Core.Data;
using SteamSync.Core.Detection;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;
using SteamSync.UI.ViewModels;
using Xunit.Abstractions;

namespace SteamSync.Core.Tests;

public sealed class WorkflowTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSync-Workflow-");
    private readonly SyncLogger _log = new(false);
    private string Root => _root.FullName;
    public void Dispose() => _root.Delete(true);

    private AppSettings Settings(int profiles)
    {
        var ids = Enumerable.Range(1, profiles).Select(i => i.ToString()).ToList();
        foreach (var id in ids) _root.CreateSubdirectory($"userdata/{id}/config");
        return new AppSettings { SteamInstallPath = Root, SelectedProfiles = ids, SteamGridDbApiKey = "fixture" };
    }

    private sealed class ClosedSteam : ISteamProcess
    {
        public bool IsRunning() => false;
        public Task<bool> StopAsync(SyncLogger logger) => throw new InvalidOperationException();
        public bool Launch(SyncLogger logger) => throw new InvalidOperationException();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task IncrementalWorkflow(int profiles)
    {
        int count = int.TryParse(Environment.GetEnvironmentVariable("STEAMSYNC_BENCH_GAMES"), out var size)
            && size is 100 or 1000 ? size : 3;
        var settings = Settings(profiles);
        for (int run = 0; run < 3; run++)
        {
            var n = run == 2 ? count + 1 : count;
            using var provider = new BenchmarkFixture(n);
            var service = new GameDetectionService(_log);
            service.RegisterDetector(provider);
            var workflow = new LibraryWorkflow(Root, _log, provider, new ClosedSteam());
            var clock = Stopwatch.StartNew();
            var saved = workflow.Load();
            long load = clock.ElapsedMilliseconds;
            var games = await workflow.DiscoverAsync(settings, false, null, default, service);
            long visible = clock.ElapsedMilliseconds;
            Assert.Equal(0, provider.Grid + provider.Store + provider.Downloads);
            Assert.Equal(n, games.Count);
            Assert.Equal(run == 0 ? 0 : count, saved.Count);
            var failures = await workflow.EnrichAsync(settings, default);
            int enriched = workflow.MediaRowsSaved;
            var result = await workflow.SyncAsync(settings, false, default);
            output.WriteLine($"games={n} profiles={profiles} pass={run} load={load} visible={visible} total={clock.ElapsedMilliseconds} " +
                $"store={provider.Store} grid={provider.Grid} downloads={provider.Downloads} bytes={provider.Downloads * BenchmarkFixture.Image.Length} " +
                $"cache={workflow.CacheWrites} gridWrites={workflow.GridWrites} generated={workflow.VariantsGenerated} " +
                $"vdf={result.FilesWritten} mediaRows={enriched + workflow.MediaRowsSaved} failures={failures + result.Errors.Count}");
            Assert.Empty(result.Errors);
            Assert.Equal(0, failures);
            Assert.Contains($"VDF writes {result.FilesWritten}", _log.FullLogText);
            var changed = run == 0 ? count : run == 1 ? 0 : 1;
            Assert.Equal(changed, enriched);
            Assert.Equal(changed, workflow.MediaRowsSaved);
            Assert.Equal(2 * changed, provider.Store);
            Assert.Equal(6 * changed, provider.Grid);
            Assert.Equal(5 * changed, provider.Downloads);
            Assert.Equal(5 * changed * profiles, workflow.GridWrites);
            Assert.Equal(changed == 0 ? 0 : 5 * changed + 1, workflow.CacheWrites);
            Assert.Equal(0, workflow.VariantsGenerated);
            Assert.Equal(changed == 0 ? 0 : profiles, result.FilesWritten);
        }
    }

    [Fact]
    public async Task BusyArtworkCacheClearsPersistedSuccessAcrossProfiles()
    {
        var settings = Settings(2);
        using var provider = new BenchmarkFixture(1);
        var workflow = new LibraryWorkflow(Root, _log, provider, new ClosedSteam());
        using (var db = workflow.OpenDatabase())
            new GameRepository(db).UpsertMany(await provider.DetectGamesAsync());
        Assert.Empty((await workflow.SyncAsync(settings, false, default)).Errors);
        Assert.True(Assert.Single(workflow.Load()).ArtworkCached);
        using (File.Open(Path.Combine(Root, "Cache", "Media", "media.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.NotEmpty((await workflow.SyncAsync(settings, false, default)).Errors);
        Assert.False(Assert.Single(workflow.Load()).ArtworkCached);
        Assert.Empty((await workflow.SyncAsync(settings, false, default)).Errors);
        Assert.True(Assert.Single(workflow.Load()).ArtworkCached);
        Assert.Equal(0, workflow.GridWrites);
    }

    [Fact]
    public async Task PartialProfileFailureDoesNotAdvanceLastSynced()
    {
        var settings = Settings(2);
        File.WriteAllBytes(SteamPathResolver.GetShortcutsVdfPath("2", Root)!, [1, 2]);
        using var provider = new BenchmarkFixture(1);
        var workflow = new LibraryWorkflow(Root, _log, provider, new ClosedSteam());
        using (var db = workflow.OpenDatabase())
            new GameRepository(db).UpsertMany(await provider.DetectGamesAsync());
        var result = await workflow.SyncAsync(settings, false, default);
        Assert.Equal(1, result.FilesWritten);
        Assert.NotEmpty(result.Errors);
        var row = Assert.Single(workflow.Load());
        Assert.Null(row.LastSynced);
        Assert.False(row.ArtworkCached);
        File.WriteAllBytes(SteamPathResolver.GetShortcutsVdfPath("2", Root)!, ShortcutsVdfWriter.Serialize([]));
        Assert.Empty((await workflow.SyncAsync(settings, false, default)).Errors);
        Assert.NotNull(Assert.Single(workflow.Load()).LastSynced);
    }

    [Fact]
    public async Task ToggleSaveRestartInstallAndRepairOnlySelectedProfiles()
    {
        var settings = Settings(2);
        var path = Path.Combine(Root, "settings.json");
        var store = new SettingsStore(path);
        store.Save(s =>
        {
            s.SelectedProfiles = ["1"];
            s.SteamInstallPath = Root;
            s.SteamGridDbApiKey = settings.SteamGridDbApiKey;
            s.IncludeUninstalledGames = true;
        });
        using var provider = new BenchmarkFixture(2);
        var workflow = new LibraryWorkflow(Root, _log, provider, new ClosedSteam());
        var games = await provider.DetectGamesAsync();
        foreach (var g in games)
        {
            g.SourceId = g.Title;
            g.IsInstalled = false;
            g.InstallExe = g.ExePath = "explorer.exe";
            g.InstallArguments = g.LaunchArguments = "install";
        }
        using (var db = workflow.OpenDatabase()) new GameRepository(db).UpsertMany(games);
        var vm = new GameListViewModel(store, Root, _log);
        var preferences = new SettingsViewModel(store);
        await preferences.RefreshProfilesAsync();
        await vm.LoadAsync();
        vm.Games[1].IsSelected = false;
        await vm.ShutdownAsync();
        var result = await workflow.SyncAsync(store.Current, false, default);
        Assert.Empty(result.Errors);
        var vdf = SteamPathResolver.GetShortcutsVdfPath("1", Root)!;
        var entry = Assert.Single(ShortcutsVdfParser.Parse(vdf));
        Assert.False(File.Exists(SteamPathResolver.GetShortcutsVdfPath("2", Root)));
        Assert.Equal(5, provider.Downloads);
        Assert.Equal(5, workflow.VariantsGenerated);
        vm.IncludeUninstalledGames = false;
        Assert.Empty(vm.Games);
        preferences.DetectXbox = false;
        preferences.SaveSettingsCommand.Execute(null);
        var reopened = new SettingsStore(path);
        Assert.False(reopened.Current.IncludeUninstalledGames);
        Assert.Equal("1", Assert.Single(reopened.Current.SelectedProfiles!));
        provider.Grid = provider.Store = provider.Downloads = 0;
        await workflow.SyncAsync(reopened.Current, false, default);
        Assert.True(Assert.Single(ShortcutsVdfParser.Parse(vdf)).IsHidden);
        Assert.Equal(0, workflow.GridWrites + workflow.CacheWrites);
        reopened.Save(s => s.IncludeUninstalledGames = true);
        await workflow.SyncAsync(reopened.Current, false, default);
        Assert.False(Assert.Single(ShortcutsVdfParser.Parse(vdf)).IsHidden);
        Assert.Equal(0, workflow.GridWrites + workflow.CacheWrites);
        var newlyInstalled = (await provider.DetectGamesAsync())[0];
        newlyInstalled.SourceId = newlyInstalled.Title;
        using (var db = workflow.OpenDatabase()) new GameRepository(db).Upsert(newlyInstalled);
        await workflow.SyncAsync(settings, false, default);
        Assert.Equal(entry.AppId, Assert.Single(ShortcutsVdfParser.Parse(vdf)).AppId);
        Assert.False(workflow.Load()[1].IsSelected);
        var missing = Path.Combine(SteamPathResolver.GetGridPath("2", Root)!, $"{entry.AppId}p.png");
        File.Delete(missing);
        var repair = await workflow.SyncAsync(settings, false, default);
        Assert.Empty(repair.Errors);
        Assert.True(File.Exists(missing));
        Assert.Equal(1, workflow.GridWrites);
        Assert.Equal(0, repair.FilesWritten + provider.Grid + provider.Store + provider.Downloads + workflow.VariantsGenerated);
    }

    [Fact]
    public async Task RapidPreferencesSurviveRestartAndClearRequiresConfirmation()
    {
        var settings = new SettingsStore(Path.Combine(Root, "settings.json"));
        using var provider = new BenchmarkFixture(3);
        var workflow = new LibraryWorkflow(Root, _log, provider, new ClosedSteam());
        using (var db = workflow.OpenDatabase())
            new GameRepository(db).UpsertMany(await provider.DetectGamesAsync());
        var vm = new GameListViewModel(settings, Root, _log);
        await vm.LoadAsync();
        vm.DeselectAllCommand.Execute(null);
        vm.SelectAllCommand.Execute(null);
        vm.Games[0].IsSelected = false;
        vm.Games[1].IsVR = true;
        await vm.ShutdownAsync();
        var saved = workflow.Load();
        Assert.False(saved[0].IsSelected);
        Assert.True(saved[1].IsSelected);
        Assert.True(saved[1].ManualVR);
        vm.ClearDatabaseCommand.Execute(null);
        Assert.True(vm.ConfirmingClear);
        vm.CancelClearCommand.Execute(null);
        await vm.ConfirmClearCommand.ExecuteAsync(null);
        Assert.Equal(3, workflow.Load().Count);
        vm.ClearDatabaseCommand.Execute(null);
        await vm.ConfirmClearCommand.ExecuteAsync(null);
        Assert.Empty(workflow.Load());
    }

    private sealed class MatchHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string json = JsonSerializer.Serialize(new { success = true, data = new[]
            {
                new { id = 201, name = "Most Wanted", release_date = 1351555200 },
                new { id = 202, name = "Most Wanted", release_date = 1132012800 }
            }});
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(json) });
        }
    }

    [Fact]
    public async Task FixMatchOpensWithOptionsCanCorrectAnEditionAndResetWithoutChangingAnother()
    {
        static DetectedGame Edition(string id, bool installed = false) => new()
        {
            Title = "Most Wanted", SourceId = id, Platform = "GOG", IsOwned = true, IsInstalled = installed,
            ExePath = installed ? $@"C:\Games\{id}\play.exe" : "explorer.exe",
            LaunchArguments = installed ? "-play" : $"goggalaxy://openGameView/{id}",
            NeedsMatchReview = true, MatchChecked = true, ManualVR = false, StoreChecked = true
        };
        var settings = Settings(1);
        using var handler = new MatchHandler();
        var library = new LibraryWorkflow(Root, _log, handler, new ClosedSteam());
        var older = Edition("2005");
        var newer = Edition("2012");
        newer.SetGridMatch(201);
        using (var db = library.OpenDatabase()) new GameRepository(db).UpsertMany([older, newer]);
        var store = new SettingsStore(Path.Combine(Root, "settings.json"));
        store.Save(s => s.IncludeUninstalledGames = true);
        var list = new GameListViewModel(store, Root, _log);
        await list.LoadAsync();
        Assert.True(list.IsReviewPromptVisible);
        list.ShowMatchesForReviewCommand.Execute(null);
        Assert.Equal(2, list.Games.Count);
        Assert.Equal(older.SourceId, list.Games[0].SourceId);
        await using (var vm = new FixMatchViewModel(older, library.CreateMediaService(settings)))
        {
            bool? accepted = null;
            vm.RequestClose += saved => accepted = saved;
            await vm.OpenAsync();
            Assert.Equal(2, vm.Candidates.Count);
            Assert.Equal(201, vm.Selected?.Id);
            Assert.True(vm.CanApply);
            vm.Selected = vm.Candidates.Single(c => c.Year == 2005);
            vm.CancelCommand.Execute(null);
            Assert.False(accepted);
            Assert.Null(older.ManualMatchId);
            Assert.True(library.Load().Single(g => g.Id == older.Id).NeedsMatchReview);
            vm.ApplyCommand.Execute(null);
            Assert.True(accepted);
            Assert.Equal(202, vm.Choice);
            library.ChangeMatch(older.Id, older.SourcePlatform, older.SourceId, vm.Choice);
        }
        await list.LoadAsync();
        Assert.Equal(2, list.Games.Count);
        Assert.False(list.IsReviewPromptVisible);
        var reopened = new LibraryWorkflow(Root, _log, handler, new ClosedSteam());
        using (var db = reopened.OpenDatabase())
            new GameRepository(db).Reconcile([Edition("2012"), Edition("2005", true)], ["GOG"]);
        var saved = reopened.Load().Single(g => g.Id == older.Id);
        Assert.Equal(202, saved.ManualMatchId);
        Assert.Equal("-play", saved.LaunchArguments);
        Assert.False(saved.ManualVR);
        Assert.False(saved.NeedsMatchReview);
        Assert.Equal(older.SteamAppId, saved.SteamAppId);
        Assert.Throws<InvalidOperationException>(() => reopened.ChangeMatch(saved.Id, "GOG", "2012", 99));
        await using (var vm = new FixMatchViewModel(saved, reopened.CreateMediaService(settings)))
        {
            Assert.Contains("#202", vm.CurrentMatch);
            await vm.OpenAsync();
            Assert.Equal(202, vm.Selected?.Id);
            Assert.Equal(2, vm.Candidates.Count);
            vm.ResetCommand.Execute(null);
            reopened.ChangeMatch(saved.Id, saved.SourcePlatform, saved.SourceId, vm.Choice);
        }
        var reset = reopened.Load().Single(g => g.Id == older.Id);
        Assert.Null(reset.ManualMatchId);
        Assert.False(reset.MatchChecked);
        await reopened.EnrichAsync(settings, default);
        var suggestion = reopened.Load().Single(g => g.Id == older.Id);
        Assert.True(suggestion.NeedsMatchReview);
        Assert.Equal(201, suggestion.SteamGridDbId);
        Assert.Null(suggestion.ManualMatchId);
        var other = reopened.Load().Single(g => g.Id == newer.Id);
        Assert.Equal(201, other.ManualMatchId);
        Assert.Equal(newer.LaunchArguments, other.LaunchArguments);
        Assert.Equal(newer.SteamAppId, other.SteamAppId);
    }

    [Fact]
    public async Task ExistingUnresolvedRowsGetASuggestionUntilThatSameMatchIsConfirmed()
    {
        var settings = Settings(1);
        using var handler = new MatchHandler();
        var library = new LibraryWorkflow(Root, _log, handler, new ClosedSteam());
        var game = new DetectedGame
        {
            Title = "Most Wanted", Platform = "GOG", SourceId = "review", IsInstalled = true,
            NeedsMatchReview = true, MatchChecked = true, StoreChecked = true
        };
        using (var db = library.OpenDatabase()) new GameRepository(db).Upsert(game);
        Assert.Equal(0, await library.EnrichAsync(settings, default));
        var provisional = Assert.Single(library.Load());
        Assert.Equal(201, provisional.SteamGridDbId);
        Assert.Null(provisional.ManualMatchId);
        Assert.True(provisional.NeedsMatchReview);
        await library.EnrichAsync(settings, default);
        Assert.Equal(0, library.MediaRowsSaved);
        Assert.True(Assert.Single(library.Load()).NeedsMatchReview);
        await using var vm = new FixMatchViewModel(provisional, library.CreateMediaService(settings));
        await vm.OpenAsync();
        Assert.Equal(201, vm.Selected?.Id);
        vm.ApplyCommand.Execute(null);
        library.ChangeMatch(game.Id, game.SourcePlatform, game.SourceId, vm.Choice);
        var saved = Assert.Single(library.Load());
        Assert.Equal(201, saved.ManualMatchId);
        Assert.False(saved.NeedsMatchReview);
        Assert.Equal(game.SteamAppId, saved.SteamAppId);
    }

    [Fact]
    public async Task ReviewHeaderReversesAndShowMeAlwaysPutsPendingRowsFirstWithoutFiltering()
    {
        var store = new SettingsStore(Path.Combine(Root, "settings.json"));
        var library = new LibraryWorkflow(Root, _log);
        static DetectedGame Row(string name, bool review) => new()
        {
            SourceId = name, Title = name, Platform = "GOG", IsInstalled = true, NeedsMatchReview = review
        };
        using (var db = library.OpenDatabase())
            new GameRepository(db).UpsertMany([Row("Zulu", true), Row("Alpha", false), Row("Bravo", true)]);
        var list = new GameListViewModel(store, Root, _log);
        await list.LoadAsync();
        Assert.True(list.IsReviewPromptVisible);
        list.ShowMatchesForReviewCommand.Execute(null);
        Assert.False(list.IsReviewPromptVisible);
        Assert.Equal("NeedsMatchReview", list.CurrentSortColumn);
        Assert.Equal(["Bravo", "Zulu", "Alpha"], list.Games.Select(g => g.Title));
        list.SortCommand.Execute("NeedsMatchReview");
        Assert.Equal(["Alpha", "Bravo", "Zulu"], list.Games.Select(g => g.Title));
        await list.LoadAsync();
        list.ShowMatchesForReviewCommand.Execute(null);
        Assert.Equal(["Bravo", "Zulu", "Alpha"], list.Games.Select(g => g.Title));
        list.SortCommand.Execute("Title");
        Assert.Equal(["Alpha", "Bravo", "Zulu"], list.Games.Select(g => g.Title));
        list.SortCommand.Execute("NeedsMatchReview");
        Assert.Equal(["Bravo", "Zulu", "Alpha"], list.Games.Select(g => g.Title));
    }

    [Fact]
    public async Task ReviewReminderOptOutSurvivesRestartAndOtherSettingsSavesUntilReenabled()
    {
        var path = Path.Combine(Root, "settings.json");
        File.WriteAllText(path, "{}");
        var store = new SettingsStore(path);
        var settings = new SettingsViewModel(store);
        Assert.True(settings.ShowMatchReviewPrompt);
        var list = new GameListViewModel(store, Root, _log);
        await list.LoadAsync();
        Assert.False(list.IsReviewPromptVisible);
        using (var db = new LibraryWorkflow(Root, _log).OpenDatabase())
            new GameRepository(db).Upsert(new DetectedGame
            {
                SourceId = "pending", Platform = "GOG", Title = "Pending", IsInstalled = true, NeedsMatchReview = true
            });
        await list.LoadAsync();
        Assert.True(list.IsReviewPromptVisible);
        await list.DisableReviewPromptCommand.ExecuteAsync(null);
        Assert.False(list.IsReviewPromptVisible);
        Assert.False(settings.ShowMatchReviewPrompt);
        settings.DetectEpic = false;
        settings.SaveSettingsCommand.Execute(null);
        var reopened = new SettingsStore(path);
        Assert.False(reopened.Current.ShowMatchReviewPrompt);
        var next = new GameListViewModel(reopened, Root, _log);
        await next.LoadAsync();
        Assert.False(next.IsReviewPromptVisible);
        Assert.True(Assert.Single(next.Games).NeedsMatchReview);
        var preferences = new SettingsViewModel(reopened) { ShowMatchReviewPrompt = true };
        preferences.SaveSettingsCommand.Execute(null);
        await next.LoadAsync();
        Assert.True(next.IsReviewPromptVisible);
        Assert.True(new SettingsStore(path).Current.ShowMatchReviewPrompt);
    }
}
