using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;

namespace SteamSync.Core.Tests;

public sealed class SteamOwnershipTests : IDisposable
{
    private const string Owned = """{"response":{"game_count":1,"games":[{"appid":99,"name":"Drive II"}]}}""";
    private const string Empty = """{"response":{"game_count":0}}""";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSyncOwned-");
    private readonly Client _client = new();
    private readonly Clock _clock = new();
    private readonly Api _api = new();
    private readonly HttpClient _http;
    private readonly SteamInjectorService _injector;

    public SteamOwnershipTests()
    {
        _http = new(_api);
        _injector = new(new SyncLogger(false), _root.FullName, _client, new SteamOwnership(_http, "AB12", _clock));
        foreach (var id in new[] { "1", "2" }) Directory.CreateDirectory(Path.GetDirectoryName(PathFor(id))!);
    }

    public void Dispose()
    {
        _http.Dispose();
        _root.Delete(true);
    }

    private string PathFor(string profile) => Path.Combine(_root.FullName, "userdata", profile, "config", "shortcuts.vdf");
    private static DetectedGame Game(uint id = 100) => new()
    {
        Title = "My display title", SourceTitle = "Drive 2", SourceId = $"drive-{id}", Platform = "GOG",
        SteamAppId = id, OfficialSteamAppId = 99, IsInstalled = true, IsOwned = true, ExePath = @"C:\drive.exe"
    };

    [Fact]
    public async Task AutomatedWorkflowOnlyWritesArtworkForNonOwningProfile()
    {
        var path = _root.FullName;
        var settings = new Data.SettingsStore(Path.Combine(path, "preferences.json"));
        settings.Save(s =>
        {
            s.SteamInstallPath = path;
            s.SelectedProfiles = ["1", "2"];
            s.AutoSyncEnabled = true;
            s.SteamGridDbApiKey = "fixture";
        });
        _api.Response = """{"response":{"game_count":1,"games":[{"appid":1,"name":"Fixture 00001"}]}}""";
        var log = new SyncLogger(false);
        using var provider = new BenchmarkFixture(1);
        var detector = new Detection.GameDetectionService(log);
        detector.RegisterDetector(provider);
        var workflow = new LibraryWorkflow(path, log, provider, _client, new SteamOwnership(_http, "AB12", _clock));
        var vm = new UI.ViewModels.GameListViewModel(settings, path, log, workflow);
        await vm.RunAutomaticAsync(detector);
        Assert.False(File.Exists(PathFor("1")));
        Assert.False(Directory.Exists(SteamPathResolver.GetGridPath("1", path)));
        Assert.Single(ShortcutsVdfParser.Parse(PathFor("2")));
        Assert.Equal(5, workflow.GridWrites);
        Assert.True(Assert.Single(workflow.Load()).ArtworkCached);
        await vm.RunAutomaticAsync(detector);
        Assert.Equal(0, workflow.GridWrites);
        Assert.Equal(2, _api.Requests);
        Assert.Equal(5, provider.Downloads);
        await vm.ShutdownAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FiltersPerProfileRegardlessOfInstallationAndReusesCache(bool installed)
    {
        var game = Game();
        game.IsInstalled = installed;
        var result = await _injector.SyncAsync([game], ["1", "2"], true);
        Assert.Empty(result.Errors);
        Assert.False(File.Exists(PathFor("1")));
        Assert.Empty(result.ProfileAppIds["1"]);
        Assert.Contains(100u, result.NativeAppIds["1"]);
        Assert.Equal(100u, result.ProfileAppIds["2"][100]);
        Assert.True(game.IsSelected);
        Assert.Equal(0, (await _injector.ForceSyncAsync([game], ["2", "1"], true)).FilesWritten);
        Assert.Equal(2, _api.Requests);
    }

    [Fact]
    public async Task OwnershipChangesReversiblyHideOnlyVerifiedManagedEntries()
    {
        _api.Response = Empty;
        var game = Game();
        Assert.Equal(1, (await _injector.SyncAsync([game], ["1"], true)).ShortcutsAdded);
        var path = PathFor("1");
        var entries = ShortcutsVdfParser.Parse(File.ReadAllBytes(path));
        entries.Add(new SteamShortcut { AppName = game.Title, Exe = "user.exe", AppId = 500 });
        File.WriteAllBytes(path, ShortcutsVdfWriter.Serialize(entries));
        _clock.Advance();
        _api.Response = Owned;
        Assert.Equal(1, (await _injector.SyncAsync([game], ["1"], true)).ShortcutsUpdated);
        entries = ShortcutsVdfParser.Parse(File.ReadAllBytes(path));
        Assert.True(entries.Single(e => e.AppId == 100).IsHidden);
        Assert.False(entries.Single(e => e.AppId == 500).IsHidden);
        Assert.Equal(0, (await _injector.SyncAsync([game], ["1"], true)).FilesWritten);
        _clock.Advance();
        _api.Response = Empty;
        Assert.Equal(1, (await _injector.SyncAsync([game], ["1"], true)).ShortcutsUpdated);
        entries = ShortcutsVdfParser.Parse(File.ReadAllBytes(path));
        Assert.Equal(2, entries.Count);
        Assert.False(entries.Single(e => e.AppId == 100).IsHidden);
    }

    [Theory]
    [InlineData("Drive II Remastered", 99)]
    [InlineData("Drive II Gold Edition", 99)]
    [InlineData("Drive III", 99)]
    [InlineData("Drive 2", 101)]
    [InlineData("Drive 2", null)]
    public async Task NeverExcludesOnTitleAloneOrConflictingIdentity(string source, int? id)
    {
        var game = Game();
        game.SourceTitle = source;
        game.OfficialSteamAppId = (uint?)id;
        var result = await _injector.SyncAsync([game], ["1"], true);
        Assert.Equal(1, result.ShortcutsAdded);
        Assert.Empty(result.NativeAppIds["1"]);
    }

    [Theory]
    [InlineData("""{"response":{}}""")]
    [InlineData("""{"response":{"game_count":2,"games":[{"appid":99,"name":"Drive II"}]}}""")]
    [InlineData("{")]
    [InlineData(null)]
    public async Task UnavailableLibraryWarnsWithoutLeakingCredentialsAndRetries(string? response)
    {
        _api.Response = response;
        var result = await _injector.SyncAsync([Game()], ["1"], true);
        Assert.Equal(1, result.ShortcutsAdded);
        Assert.Empty(result.Errors);
        Assert.DoesNotContain("AB12", Assert.Single(result.Messages));
        _clock.Advance();
        _api.Response = Owned;
        Assert.Equal(1, (await _injector.SyncAsync([Game()], ["1"], true)).ShortcutsUpdated);
    }

    [Fact]
    public async Task OutageUsesLastGoodSnapshotForAtMostOneHour()
    {
        Assert.Equal(0, (await _injector.SyncAsync([Game()], ["1"], true)).ShortcutsAdded);
        _api.Response = null;
        _clock.Advance();
        var stale = await _injector.SyncAsync([Game()], ["1"], true);
        Assert.Contains(stale.Messages, m => m.Contains("cached ownership"));
        Assert.Equal(0, stale.ShortcutsAdded);
        Assert.Equal(0, (await _injector.SyncAsync([Game()], ["1"], true)).ShortcutsAdded);
        Assert.Equal(2, _api.Requests);
        for (int i = 0; i < 3; i++) _clock.Advance();
        Assert.Equal(1, (await _injector.SyncAsync([Game()], ["1"], true)).ShortcutsAdded);
    }

    [Fact]
    public async Task SteamStartingDuringStagingAbortsCommit()
    {
        _client.StartDuringStaging = true;
        var result = await _injector.SyncAsync([Game()], ["2"], true);
        Assert.Contains("Steam started", Assert.Single(result.Errors));
        Assert.False(File.Exists(PathFor("2")));
        Assert.False(File.Exists(PathFor("2") + ".steamsync.pending"));
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _time;
        public void Advance() => _time = _time.AddMinutes(16);
    }

    private sealed class Client : ISteamProcess
    {
        private int _checks;
        public bool StartDuringStaging;
        public bool IsRunning() => StartDuringStaging && ++_checks > 1;
        public Task<bool> StopAsync(SyncLogger logger) => throw new InvalidOperationException();
        public bool Launch(SyncLogger logger) => throw new InvalidOperationException();
    }

    private sealed class Api : HttpMessageHandler
    {
        public int Requests;
        public string? Response = Owned;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Assert.Equal("AB12", Assert.Single(request.Headers.GetValues("x-webapi-key")));
            var uri = request.RequestUri!;
            Assert.DoesNotContain("AB12", uri.Query);
            Assert.Equal("api.steampowered.com", uri.Host);
            if (Response == null) throw new HttpRequestException("AB12");
            string response = uri.Query.Contains("steamid=76561197960265729&") ? Response : Empty;
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(response) });
        }
    }
}
