using System.Net.WebSockets;
using SteamSync.Core.Data;
using SteamSync.Core.Detection;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;
using SteamSync.UI.ViewModels;

namespace SteamSync.Core.Tests;

public sealed class LiveShortcutTests : IDisposable, ISteamProcess
{
    private const uint Actual = 0x80000001;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSync-LiveAdd-");
    private readonly SyncLogger _log = new(false);
    private readonly BenchmarkFixture _fixture = new(1);
    private readonly GameDetectionService _service;
    private readonly SettingsStore _settings;
    private readonly LibraryWorkflow _workflow;
    private readonly string _path;
    private bool _running = true;
    private string? _active = "1";
    private readonly SteamArtworkRefreshTests.ScriptedSocket _socket = new(
        ("""{"id":1,"result":{"result":{"value":2147483649}}}""", WebSocketMessageType.Text, true));

    public LiveShortcutTests()
    {
        _path = Path.Combine(_root.CreateSubdirectory("userdata/1/config").FullName, "shortcuts.vdf");
        _root.CreateSubdirectory("userdata/2/config");
        _settings = new SettingsStore(Path.Combine(_root.FullName, "preferences.json"));
        _settings.Save(s =>
        {
            s.SteamInstallPath = _root.FullName;
            s.SelectedProfiles = ["1"];
            s.LiveArtworkEnabled = true;
        });
        _service = new GameDetectionService(_log);
        _service.RegisterDetector(_fixture);
        _workflow = new LibraryWorkflow(_root.FullName, _log, _fixture, this)
        {
            LiveSessionFactory = () => new SteamArtworkRefresh(_log, () => _active,
                (_, _, _, _) => Task.FromResult(true), _ => Task.FromResult<WebSocket>(_socket))
        };
    }

    public bool IsRunning() => _running;
    public Task<bool> StopAsync(SyncLogger logger) => throw new InvalidOperationException();
    public bool Launch(SyncLogger logger) => throw new InvalidOperationException();
    public void Dispose()
    {
        _fixture.Dispose();
        _socket.Dispose();
        _root.Delete(true);
    }

    private async Task<DetectedGame> Detect() => Assert.Single(await _workflow.DiscoverAsync(
        _settings.Current, false, null, default, _service));

    [Fact]
    public async Task ManualDetectionAndFullRescanAddOnceWithoutSyncOrSteamFileWrites()
    {
        var root = _root.CreateSubdirectory("games");
        var folder = root.CreateSubdirectory("Fixture 00001");
        using (var file = File.Create(Path.Combine(folder.FullName, "Fixture.exe")))
            file.SetLength(10 * 1024 * 1024);
        _settings.Save(s =>
        {
            s.AutoSyncEnabled = false;
            s.DetectEpic = s.DetectGog = s.DetectUbisoft = s.DetectEa = false;
            s.DetectBattleNet = s.DetectRockstar = s.DetectXbox = false;
            s.CustomScanDirectories = [root.FullName];
        });
        var vm = new GameListViewModel(_settings, _root.FullName, _log, _workflow);
        await vm.DetectGamesCommand.ExecuteAsync(null);
        Assert.Contains("Steam added 1", vm.StatusMessage);
        await vm.FullRescanCommand.ExecuteAsync(null);
        Assert.Single(_socket.Requests);
        Assert.False(File.Exists(_path));
        Assert.False(File.Exists(_path + ".steamsync.json"));
        Assert.False(File.Exists(_path + ".steamsync.pending"));
        Assert.True(File.Exists(_path + ".steamsync.live"));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ScheduledDetectionAddsOnlyToActiveProfileAndHonorsSelection()
    {
        _settings.Save(s => { s.AutoSyncEnabled = true; s.SelectedProfiles = ["2", "1"]; });
        var game = await Detect();
        using (var db = _workflow.OpenDatabase())
        {
            game.IsSelected = false;
            new GameRepository(db).Update(game);
        }
        var vm = new GameListViewModel(_settings, _root.FullName, _log, _workflow);
        await vm.RunAutomaticAsync(_service);
        Assert.Empty(_socket.Requests);
        Assert.Single(vm.Games).IsSelected = true;
        await vm.RunAutomaticAsync(_service);
        Assert.Contains("Steam added 1", vm.StatusMessage);
        Assert.Single(_socket.Requests);
        Assert.True(File.Exists(_path + ".steamsync.live"));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root.FullName, "userdata", "2", "config")));
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ChangedTargetAfterLiveAddIsNeitherAdoptedNorDuplicated()
    {
        var game = await Detect();
        Assert.Contains("Steam added 1", await _workflow.TryAddDetectedAsync(_settings.Current, default));
        ShortcutsVdfWriter.Write(_path, [new SteamShortcut
            { AppId = Actual, AppName = game.Title, Exe = @"C:\Other\game.exe", Tags = ["Mine"] }]);
        var before = File.ReadAllBytes(_path);
        _running = false;
        var result = await _workflow.SyncAsync(_settings.Current, false, default);
        Assert.Contains("Could not verify", Assert.Single(result.Errors));
        Assert.Equal(before, File.ReadAllBytes(_path));
        Assert.False(File.Exists(_path + ".steamsync.json"));
    }

    [Fact]
    public async Task RunningSyncUsesSteamAssignedIdAndClosedMergePreservesIt()
    {
        var game = await Detect();
        var result = await _workflow.SyncAsync(_settings.Current, false, default);
        Assert.Equal(1, result.ShortcutsAdded);
        Assert.Equal(Actual, result.ProfileAppIds["1"][game.SteamAppId]);
        Assert.False(File.Exists(_path));
        var persisted = new SteamShortcut { AppId = Actual, AppName = game.Title, Exe = game.ExePath!,
            StartDir = Path.GetDirectoryName(game.ExePath!)!, Tags = ["Favorite"], LastPlayTime = 99 };
        ShortcutsVdfWriter.Write(_path, [persisted]);
        var before = File.ReadAllBytes(_path);
        var again = await _workflow.SyncAsync(_settings.Current, false, default);
        Assert.Equal(Actual, again.ProfileAppIds["1"][game.SteamAppId]);
        Assert.Equal(before, File.ReadAllBytes(_path));
        Assert.Single(_socket.Requests);
        _running = false;
        var closed = await _workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(closed.Errors);
        Assert.Equal(Actual, closed.ProfileAppIds["1"][game.SteamAppId]);
        var saved = Assert.Single(ShortcutsVdfParser.Parse(_path));
        Assert.True(saved.IsManagedBySteamSync);
        Assert.Contains("Favorite", saved.Tags);
        Assert.Contains("Installed", saved.Tags);
        Assert.Equal(99u, saved.LastPlayTime);
        Assert.Equal(0, (await _workflow.SyncAsync(_settings.Current, false, default)).FilesWritten);
        Assert.Equal(game.SteamAppId, Assert.Single(_workflow.Load()).SteamAppId);
    }

    [Fact]
    public async Task OnlyCurrentObservationsInSelectedRunningProfileAreEligible()
    {
        var game = await Detect();
        _running = false;
        Assert.Null(await _workflow.TryAddDetectedAsync(_settings.Current, default));
        _running = true;
        _active = "2";
        Assert.Contains("not selected", await _workflow.TryAddDetectedAsync(_settings.Current, default));
        _active = "1";
        _settings.Save(s => s.LiveArtworkEnabled = false);
        Assert.Null(await _workflow.TryAddDetectedAsync(_settings.Current, default));
        _settings.Save(s => s.LiveArtworkEnabled = true);
        await _workflow.SyncAsync(_settings.Current, false, default, replayGameId: game.Id);
        await _workflow.DiscoverAsync(_settings.Current, false, null, default, new GameDetectionService(_log));
        Assert.Null(await _workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(_socket.Requests);
        Assert.False(File.Exists(_path));
        Assert.False(File.Exists(_path + ".steamsync.live"));
    }

    [Fact]
    public async Task UserShortcutAndPendingRecoveryNeverTriggerAnAdd()
    {
        var game = await Detect();
        ShortcutsVdfWriter.Write(_path, [new SteamShortcut { AppId = Actual, AppName = game.Title }]);
        var before = File.ReadAllBytes(_path);
        Assert.Contains("similar shortcut", await _workflow.TryAddDetectedAsync(_settings.Current, default));
        File.WriteAllText(_path + ".steamsync.pending", "incomplete");
        Assert.Contains("deferred", await _workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(_socket.Requests);
        Assert.Equal(before, File.ReadAllBytes(_path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnconfirmedAddIsNotRetriedOrAdoptedByTitle(bool savedBySteam)
    {
        var game = await Detect();
        var result = new ShortcutProfile(_path).AddLive([game], (_, _, _) => Task.FromResult<uint?>(null), [], default);
        Assert.Equal(0, result.Added);
        Assert.Contains("earlier addition", await _workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(_socket.Requests);
        if (savedBySteam)
            ShortcutsVdfWriter.Write(_path, [new SteamShortcut { AppId = Actual, AppName = game.Title, Exe = game.ExePath! }]);
        _running = false;
        var closed = await _workflow.SyncAsync(_settings.Current, false, default);
        Assert.Equal(savedBySteam, closed.HasErrors);
        var sc = Assert.Single(ShortcutsVdfParser.Parse(_path));
        Assert.Equal(!savedBySteam, sc.IsManagedBySteamSync);
        Assert.Equal(savedBySteam ? Actual : game.SteamAppId, sc.AppId);
    }

    private (string ScanRoot, string GameFolder, string MovedFolder, string ExePath) SetupCustomFolder()
    {
        var scanRoot = _root.CreateSubdirectory("custom-games").FullName;
        var movedRoot = _root.CreateSubdirectory("custom-moved").FullName;
        var gameFolder = Path.Combine(scanRoot, "Fixture 00001");
        var movedFolder = Path.Combine(movedRoot, "Fixture 00001");
        Directory.CreateDirectory(gameFolder);
        var exePath = Path.Combine(gameFolder, "Fixture.exe");
        File.WriteAllBytes(exePath, [1, 2]);
        _settings.Save(s =>
        {
            s.DetectEpic = s.DetectGog = s.DetectUbisoft = s.DetectEa = false;
            s.DetectBattleNet = s.DetectRockstar = s.DetectXbox = false;
            s.CustomScanDirectories = [scanRoot];
        });
        return (scanRoot, gameFolder, movedFolder, exePath);
    }

    private LibraryWorkflow CreateScriptedWorkflow(SteamArtworkRefreshTests.ScriptedSocket socket) =>
        new(_root.FullName, _log, _fixture, this)
        {
            LiveSessionFactory = () => new SteamArtworkRefresh(_log, () => _active,
                (_, _, _, _) => Task.FromResult(true), _ => Task.FromResult<WebSocket>(socket))
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomMoveOutWithZeroDetectedRemovesLiveAndFinalizesOnExit(bool steamFlushedRemoval)
    {
        var (_, gameFolder, movedFolder, _) = SetupCustomFolder();
        using var socket = new SteamArtworkRefreshTests.ScriptedSocket(
            ("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true));
        var workflow = CreateScriptedWorkflow(socket);

        var initial = Assert.Single(await workflow.DiscoverAsync(_settings.Current, false, null, default));
        _running = false;
        var seeded = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(seeded.Errors);
        var originalId = Assert.Single(ShortcutsVdfParser.Parse(_path)).AppId;
        var beforeVdf = File.ReadAllBytes(_path);
        _running = true;

        Directory.Move(gameFolder, movedFolder);
        var missing = Assert.Single(await workflow.DiscoverAsync(_settings.Current, false, null, default));
        Assert.False(missing.IsInstalled);
        Assert.Equal(initial.SteamAppId, missing.SteamAppId);

        var liveMessage = await workflow.TryAddDetectedAsync(_settings.Current, default);
        Assert.Contains("Steam removed 1 live shortcut", liveMessage);
        Assert.Single(socket.Requests);
        Assert.Contains("RemoveShortcut", socket.Requests[0]);
        Assert.Contains(originalId.ToString(), socket.Requests[0]);
        Assert.Equal(beforeVdf, File.ReadAllBytes(_path));
        Assert.True(File.Exists(_path + ".steamsync.live"));

        if (steamFlushedRemoval) ShortcutsVdfWriter.Write(_path, []);
        _running = false;
        var closed = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(closed.Errors);
        Assert.Equal(1, closed.ShortcutsRemoved);
        Assert.Empty(ShortcutsVdfParser.Parse(_path));
        Assert.DoesNotContain(originalId.ToString(), File.ReadAllText(_path + ".steamsync.json"), StringComparison.Ordinal);
        Assert.False(File.Exists(_path + ".steamsync.live"));
    }

    [Theory]
    [InlineData(2147483650u, false)]
    [InlineData(2147483650u, true)]
    [InlineData(2147483649u, false)]
    public async Task CustomMoveOutAndReturnRemovesAndRecreatesLiveEvenWithStaleVdf(uint returnedId, bool includeUninstalled)
    {
        var (_, gameFolder, movedFolder, _) = SetupCustomFolder();
        _settings.Save(s => s.IncludeUninstalledGames = includeUninstalled);
        using var socket = new SteamArtworkRefreshTests.ScriptedSocket(
            ("""{"id":1,"result":{"result":{"value":2147483649}}}""", WebSocketMessageType.Text, true),
            ("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true),
            ("{\"id\":1,\"result\":{\"result\":{\"value\":" + returnedId + "}}}", WebSocketMessageType.Text, true));
        var workflow = CreateScriptedWorkflow(socket);

        var initial = Assert.Single(await workflow.DiscoverAsync(_settings.Current, false, null, default));
        Assert.Contains("Steam added 1", await workflow.TryAddDetectedAsync(_settings.Current, default));
        var addedVdf = new SteamShortcut
        {
            AppId = Actual, AppName = initial.Title, Exe = $"\"{initial.ExePath}\"",
            StartDir = $"\"{Path.GetDirectoryName(initial.ExePath!)}\"", LaunchOptions = "",
            Tags = ["SteamSync", "Installed"]
        };
        ShortcutsVdfWriter.Write(_path, [addedVdf]);
        var staleVdf = File.ReadAllBytes(_path);

        Directory.Move(gameFolder, movedFolder);
        await workflow.DiscoverAsync(_settings.Current, false, null, default);
        var removeMsg = await workflow.TryAddDetectedAsync(_settings.Current, default);
        Assert.Contains("Steam removed 1 live shortcut", removeMsg);
        Assert.Equal(staleVdf, File.ReadAllBytes(_path));

        Directory.Move(movedFolder, gameFolder);
        var returned = Assert.Single(await workflow.DiscoverAsync(_settings.Current, false, null, default));
        Assert.True(returned.IsInstalled);
        Assert.Equal(initial.SteamAppId, returned.SteamAppId);
        var readdMsg = await workflow.TryAddDetectedAsync(_settings.Current, default);
        Assert.Contains("Steam added 1 live shortcut", readdMsg);
        Assert.Equal(3, socket.Requests.Count);
        Assert.Contains("new Set([])", socket.Requests[2]);

        var recreatedVdf = new SteamShortcut
        {
            AppId = returnedId, AppName = initial.Title, Exe = $"\"{initial.ExePath}\"",
            StartDir = $"\"{Path.GetDirectoryName(initial.ExePath!)}\"", LaunchOptions = "",
            Tags = ["Favorite"]
        };
        ShortcutsVdfWriter.Write(_path, returnedId == Actual ? [recreatedVdf] : [addedVdf, recreatedVdf]);
        _running = false;
        var closed = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(closed.Errors);
        var final = Assert.Single(ShortcutsVdfParser.Parse(_path));
        Assert.Equal(returnedId, final.AppId);
        Assert.True(final.IsManagedBySteamSync);
        Assert.Contains("Installed", final.Tags);
        Assert.Contains("Favorite", final.Tags);
        Assert.False(File.Exists(_path + ".steamsync.live"));
    }

    [Fact]
    public async Task CustomMoveOutWithCommittedShortcutReaddsLiveWithSameIdAndFinalizesOnExit()
    {
        var (_, gameFolder, movedFolder, _) = SetupCustomFolder();
        var initial = Assert.Single(await _workflow.DiscoverAsync(_settings.Current, false, null, default));
        _running = false;
        Assert.Empty((await _workflow.SyncAsync(_settings.Current, false, default)).Errors);
        var committedId = Assert.Single(ShortcutsVdfParser.Parse(_path)).AppId;
        var staleVdf = File.ReadAllBytes(_path);
        _running = true;

        using var socket = new SteamArtworkRefreshTests.ScriptedSocket(
            ("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true),
            ("{\"id\":1,\"result\":{\"result\":{\"value\":" + committedId + "}}}", WebSocketMessageType.Text, true));
        var workflow = CreateScriptedWorkflow(socket);

        Directory.Move(gameFolder, movedFolder);
        await workflow.DiscoverAsync(_settings.Current, false, null, default);
        var runningSync = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(runningSync.Errors);
        Assert.Equal(1, runningSync.ShortcutsRemoved);
        Assert.Contains("Steam removed 1 live shortcut", runningSync.LiveShortcutMessage);
        Assert.Equal(staleVdf, File.ReadAllBytes(_path));

        Directory.Move(movedFolder, gameFolder);
        await workflow.DiscoverAsync(_settings.Current, false, null, default);
        Assert.Contains("Steam added 1 live shortcut", await workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Equal(2, socket.Requests.Count);
        Assert.Contains("new Set([])", socket.Requests[1]);

        _running = false;
        var closed = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(closed.Errors);
        var saved = Assert.Single(ShortcutsVdfParser.Parse(_path));
        Assert.Equal(committedId, saved.AppId);
        Assert.True(saved.IsManagedBySteamSync);
        Assert.Contains("Installed", saved.Tags);
        Assert.False(File.Exists(_path + ".steamsync.live"));
    }

    [Fact]
    public async Task DisconnectedCustomRootAndFailedOrRenamedLiveRemovalLeaveShortcutsIntact()
    {
        var (scanRoot, gameFolder, movedFolder, _) = SetupCustomFolder();
        var initial = Assert.Single(await _workflow.DiscoverAsync(_settings.Current, false, null, default));
        _running = false;
        Assert.Empty((await _workflow.SyncAsync(_settings.Current, false, default)).Errors);
        var originalId = Assert.Single(ShortcutsVdfParser.Parse(_path)).AppId;
        var beforeVdf = File.ReadAllBytes(_path);
        _running = true;

        var disconnected = Path.Combine(_root.FullName, "disconnected-custom");
        Directory.Move(scanRoot, disconnected);
        using var socket = new SteamArtworkRefreshTests.ScriptedSocket(
            ("""{"id":1,"result":{"result":{"value":false}}}""", WebSocketMessageType.Text, true));
        var workflow = CreateScriptedWorkflow(socket);
        await workflow.DiscoverAsync(_settings.Current, false, null, default);
        Assert.Null(await workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(socket.Requests);

        Directory.Move(disconnected, scanRoot);
        Directory.Move(gameFolder, movedFolder);
        await workflow.DiscoverAsync(_settings.Current, false, null, default);
        var failed = await workflow.TryAddDetectedAsync(_settings.Current, default);
        Assert.Contains("Live remove deferred", failed);
        Assert.Single(socket.Requests);
        Assert.Equal(beforeVdf, File.ReadAllBytes(_path));
        Assert.False(File.Exists(_path + ".steamsync.live"));

        var renamed = ShortcutsVdfParser.Parse(_path);
        renamed[0].AppName = "Renamed In Steam";
        ShortcutsVdfWriter.Write(_path, renamed);
        using var secondSocket = new SteamArtworkRefreshTests.ScriptedSocket();
        var secondWorkflow = CreateScriptedWorkflow(secondSocket);
        await secondWorkflow.DiscoverAsync(_settings.Current, false, null, default);
        Assert.Contains("shortcut name changed", await secondWorkflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(secondSocket.Requests);
        Assert.Equal(originalId, Assert.Single(ShortcutsVdfParser.Parse(_path)).AppId);
    }

    [Fact]
    public async Task LegacyLiveArrayFormatStillReconcilesCleanly()
    {
        var game = await Detect();
        var legacyJson = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new
            {
                Requested = game.SteamAppId,
                Actual,
                Target = new
                {
                    Source = $"{game.SourcePlatform}:{game.SourceId}",
                    Title = game.Title,
                    Exe = $"\"{game.ExePath!}\"",
                    StartDir = $"\"{Path.GetDirectoryName(game.ExePath!)!}\"",
                    Arguments = "",
                    Vr = 0u
                }
            }
        });
        File.WriteAllText(_path + ".steamsync.live", legacyJson);
        ShortcutsVdfWriter.Write(_path, [new SteamShortcut
        {
            AppId = Actual, AppName = game.Title, Exe = game.ExePath!,
            StartDir = Path.GetDirectoryName(game.ExePath!)!, Tags = ["Favorite"]
        }]);
        _running = false;
        var closed = await _workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(closed.Errors);
        Assert.Equal(Actual, Assert.Single(ShortcutsVdfParser.Parse(_path)).AppId);
        Assert.False(File.Exists(_path + ".steamsync.live"));
    }

    [Fact]
    public async Task DetectGamesDownloadsAndPaintsLiveArtworkWithoutTouchingVdf()
    {
        var (_, _, _, _) = SetupCustomFolder();
        _settings.Save(s =>
        {
            s.AutoSyncEnabled = false;
            s.SteamGridDbApiKey = "fixture";
        });
        var repaints = new List<(uint Id, int Slot)>();
        using var socket = new SteamArtworkRefreshTests.ScriptedSocket(
            ("""{"id":1,"result":{"result":{"value":2147483649}}}""", WebSocketMessageType.Text, true));
        var workflow = new LibraryWorkflow(_root.FullName, _log, _fixture, this)
        {
            LiveSessionFactory = () => new SteamArtworkRefresh(_log, () => _active,
                (id, slot, _, _) => { repaints.Add((id, slot)); return Task.FromResult(true); },
                _ => Task.FromResult<WebSocket>(socket))
        };
        var vm = new GameListViewModel(_settings, _root.FullName, _log, workflow);
        await vm.DetectGamesCommand.ExecuteAsync(null);
        Assert.Contains("Steam added 1", vm.StatusMessage);
        Assert.Contains("5 artwork files updated.", vm.StatusMessage);
        Assert.Single(socket.Requests);
        Assert.Equal(4, repaints.Count);
        Assert.All(repaints, r => Assert.Equal(Actual, r.Id));
        var grid = SteamPathResolver.GetGridPath("1", _root.FullName)!;
        Assert.Equal(5, Directory.GetFiles(grid, $"{Actual}*").Length);
        Assert.True(Assert.Single(workflow.Load()).ArtworkCached);
        Assert.False(File.Exists(_path));
        Assert.False(File.Exists(_path + ".steamsync.json"));
        Assert.False(File.Exists(_path + ".steamsync.pending"));

        await vm.FullRescanCommand.ExecuteAsync(null);
        Assert.Single(socket.Requests);
        Assert.Equal(4, repaints.Count);
        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ReusedIdAfterLiveRemovalRefreshesExistingArtworkWithoutRedownloading()
    {
        var (_, gameFolder, movedFolder, _) = SetupCustomFolder();
        _settings.Save(s => s.SteamGridDbApiKey = "fixture");
        var repaints = new List<(uint Id, int Slot)>();
        using var socket = new SteamArtworkRefreshTests.ScriptedSocket(
            ("""{"id":1,"result":{"result":{"value":2147483649}}}""", WebSocketMessageType.Text, true),
            ("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true),
            ("""{"id":1,"result":{"result":{"value":2147483649}}}""", WebSocketMessageType.Text, true));
        var workflow = new LibraryWorkflow(_root.FullName, _log, _fixture, this)
        {
            LiveSessionFactory = () => new SteamArtworkRefresh(_log, () => _active,
                (id, slot, _, _) => { repaints.Add((id, slot)); return Task.FromResult(true); },
                _ => Task.FromResult<WebSocket>(socket))
        };

        await workflow.DiscoverAsync(_settings.Current, false, null, default);
        Assert.Contains("Steam added 1", await workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Equal("5 artwork files updated.", await workflow.SyncLiveArtworkAsync(_settings.Current, default, enrich: true));
        var downloadsBefore = _fixture.Downloads;
        Assert.Equal(4, repaints.Count);

        Directory.Move(gameFolder, movedFolder);
        await workflow.DiscoverAsync(_settings.Current, false, null, default);
        Assert.Contains("Steam removed 1", await workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Null(await workflow.SyncLiveArtworkAsync(_settings.Current, default, enrich: true));

        Directory.Move(movedFolder, gameFolder);
        await workflow.DiscoverAsync(_settings.Current, false, null, default);
        Assert.Contains("Steam added 1", await workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Equal("Live artwork refreshed.", await workflow.SyncLiveArtworkAsync(_settings.Current, default, enrich: true));
        Assert.Equal(0, workflow.GridWrites);
        Assert.Equal(downloadsBefore, _fixture.Downloads);
        Assert.Equal(8, repaints.Count);
        Assert.All(repaints, r => Assert.Equal(Actual, r.Id));
    }

    private DetectedGame SeedCommittedGreyedOut(string initialTag, bool manualHidden = false,
        string? steamTitle = null, string? customPlayExe = null, string? customPlayArgs = null)
    {
        var game = new DetectedGame
        {
            Title = "Fixture 00001", SourceTitle = "Fixture 00001",
            Platform = "EA", SourcePlatform = "EA", SourceId = "Origin.OFR.50.0001",
            IsOwned = true, IsInstalled = false, IsInstalling = initialTag == "Installing",
            IsSelected = true, SteamAppId = 0x80001234,
            InstallExe = @"C:\Windows\explorer.exe",
            InstallArguments = "\"origin2://game/launch?offerIds=Origin.OFR.50.0001&autoDownload=1\"",
            ExePath = @"C:\Windows\explorer.exe",
            StartDir = @"C:\Windows",
            LaunchArguments = "\"origin2://game/launch?offerIds=Origin.OFR.50.0001&autoDownload=1\""
        };
        using (var db = _workflow.OpenDatabase())
        {
            var repo = new GameRepository(db);
            repo.ClearAll();
            repo.Insert(game);
        }

        ShortcutsVdfWriter.Write(_path, [new SteamShortcut
        {
            AppId = Actual,
            AppName = steamTitle ?? game.Title,
            Exe = $"\"{game.InstallExe}\"",
            StartDir = $"\"{game.StartDir}\"",
            LaunchOptions = game.InstallArguments,
            IsHidden = manualHidden,
            Tags = ["SteamSync", initialTag]
        }]);
        var journal = new
        {
            Before = "missing",
            After = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_path))),
            Entries = new Dictionary<uint, object>
            {
                [Actual] = new
                {
                    Source = "EA:Origin.OFR.50.0001",
                    HiddenByUs = false,
                    Title = game.Title,
                    Exe = $"\"{game.InstallExe}\"",
                    StartDir = $"\"{game.StartDir}\"",
                    Arguments = game.InstallArguments,
                    Vr = 0u,
                    CustomPlay = customPlayExe == null ? null : new
                    {
                        Exe = $"\"{customPlayExe}\"",
                        StartDir = $"\"{Path.GetDirectoryName(customPlayExe)}\"",
                        Arguments = customPlayArgs ?? ""
                    }
                }
            }
        };
        File.WriteAllText(_path + ".steamsync.json", System.Text.Json.JsonSerializer.Serialize(journal));
        return game;
    }

    private sealed class FixedDetector(DetectedGame game) : DetectorStatus, IGameDetector
    {
        public string Name => "EA Fixture";
        public string PlatformId => "EA";
        public Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
        {
            StartScan(cancellationToken);
            InventoryRead = true;
            return Task.FromResult<IReadOnlyList<DetectedGame>>([game]);
        }
    }

    [Theory]
    [InlineData(2147483650u, "Uninstalled")]
    [InlineData(2147483649u, "Uninstalled")]
    [InlineData(2147483650u, "Installing")]
    public async Task GreyedOutShortcutTransitionsToInstalledLiveWithColorArtwork(uint newId, string initialTag)
    {
        _settings.Save(s => s.SteamGridDbApiKey = "fixture");
        var seeded = SeedCommittedGreyedOut(initialTag);
        var gameDir = _root.CreateSubdirectory("ea-game");
        var exePath = Path.Combine(gameDir.FullName, "Game.exe");
        File.WriteAllBytes(exePath, [1, 2]);
        var repaints = new List<(uint Id, int Slot)>();
        using var socket = new SteamArtworkRefreshTests.ScriptedSocket(
            ("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true),
            ("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true),
            ("{\"id\":2,\"result\":{\"result\":{\"value\":" + newId + "}}}", WebSocketMessageType.Text, true));
        var workflow = new LibraryWorkflow(_root.FullName, _log, _fixture, this)
        {
            LiveSessionFactory = () => new SteamArtworkRefresh(_log, () => _active,
                (id, slot, _, _) => { repaints.Add((id, slot)); return Task.FromResult(true); },
                _ => Task.FromResult<WebSocket>(socket))
        };

        // Generate B&W artwork for the committed greyed-out shortcut first.
        _settings.Save(s => s.IncludeUninstalledGames = true);
        var beforeSync = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(beforeSync.Errors);
        Assert.Contains("Steam updated sort order for 1 live shortcut.", beforeSync.LiveShortcutMessage);
        Assert.Single(socket.Requests);
        Assert.Contains("SetShortcutSortAs", socket.Requests[0]);
        var grid = SteamPathResolver.GetGridPath("1", _root.FullName)!;
        var posterPath = Directory.GetFiles(grid, $"{Actual}p.*").Single();
        var bwBytes = File.ReadAllBytes(posterPath);
        repaints.Clear();

        var installedService = new GameDetectionService(_log);
        installedService.RegisterDetector(new FixedDetector(new DetectedGame
        {
            Title = seeded.Title, SourceTitle = seeded.Title,
            Platform = "EA", SourcePlatform = "EA", SourceId = seeded.SourceId,
            IsOwned = true, IsInstalled = true, IsInstalling = false,
            ExePath = exePath, StartDir = gameDir.FullName, LaunchArguments = ""
        }));
        var discovered = Assert.Single(await workflow.DiscoverAsync(_settings.Current, false, null, default, installedService));
        Assert.True(discovered.IsInstalled);

        var liveMsg = await workflow.TryAddDetectedAsync(_settings.Current, default);
        Assert.Contains("Steam removed 1 live shortcut", liveMsg);
        Assert.Contains("Steam added 1 live shortcut", liveMsg);
        Assert.Equal(3, socket.Requests.Count);
        Assert.Contains("RemoveShortcut", socket.Requests[1]);
        Assert.Contains("AddShortcut", socket.Requests[2]);
        Assert.Contains("new Set([])", socket.Requests[2]);

        var artMsg = await workflow.SyncLiveArtworkAsync(_settings.Current, default, enrich: true);
        Assert.Contains("artwork file", artMsg);
        Assert.Equal(4, repaints.Count);
        Assert.All(repaints, r => Assert.Equal(newId, r.Id));
        if (newId == Actual)
            Assert.NotEqual(bwBytes, File.ReadAllBytes(posterPath));

        var replaced = new SteamShortcut
        {
            AppId = newId, AppName = seeded.Title, Exe = $"\"{exePath}\"",
            StartDir = $"\"{gameDir.FullName}\"", LaunchOptions = "", Tags = []
        };
        if (newId == Actual)
            ShortcutsVdfWriter.Write(_path, [replaced]);
        else
            ShortcutsVdfWriter.Write(_path, [ShortcutsVdfParser.Parse(_path).Single(), replaced]);

        _running = false;
        var closed = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(closed.Errors);
        var final = Assert.Single(ShortcutsVdfParser.Parse(_path));
        Assert.Equal(newId, final.AppId);
        Assert.True(final.IsManagedBySteamSync);
        Assert.Contains("Installed", final.Tags);
        Assert.DoesNotContain("Uninstalled", final.Tags);
        Assert.DoesNotContain("Installing", final.Tags);
        Assert.False(File.Exists(_path + ".steamsync.live"));
    }

    [Fact]
    public async Task LiveReplaceProtectsInstalledRenamedHiddenAndConflictingShortcuts()
    {
        var gameDir = _root.CreateSubdirectory("ea-safe");
        var exePath = Path.Combine(gameDir.FullName, "Game.exe");
        File.WriteAllBytes(exePath, [1, 2]);
        var installed = new DetectedGame
        {
            Title = "Fixture 00001", SourceTitle = "Fixture 00001",
            Platform = "EA", SourcePlatform = "EA", SourceId = "Origin.OFR.50.0001",
            IsOwned = true, IsInstalled = true, IsSelected = true,
            SteamAppId = 0x80001234, ExePath = exePath, StartDir = gameDir.FullName
        };
        var service = new GameDetectionService(_log);
        service.RegisterDetector(new FixedDetector(installed));

        // 1. Renamed in Steam
        SeedCommittedGreyedOut("Uninstalled", steamTitle: "Renamed In Steam");
        await _workflow.DiscoverAsync(_settings.Current, false, null, default, service);
        Assert.Contains("shortcut name changed", await _workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(_socket.Requests);

        // 2. Manually hidden in Steam
        SeedCommittedGreyedOut("Uninstalled", manualHidden: true);
        await _workflow.DiscoverAsync(_settings.Current, false, null, default, service);
        Assert.Null(await _workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(_socket.Requests);

        // 3. Already Installed committed shortcut
        SeedCommittedGreyedOut("Installed");
        await _workflow.DiscoverAsync(_settings.Current, false, null, default, service);
        Assert.Null(await _workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(_socket.Requests);

        // 4. Conflicting user shortcut with same title (must not remove before checking conflict)
        SeedCommittedGreyedOut("Uninstalled");
        await _workflow.DiscoverAsync(_settings.Current, false, null, default, service);
        var rows = ShortcutsVdfParser.Parse(_path);
        rows.Add(new SteamShortcut { AppId = 0x80009999, AppName = "Fixture 00001", Exe = @"C:\Other\x.exe" });
        ShortcutsVdfWriter.Write(_path, rows);
        Assert.Contains("similar shortcut already exists", await _workflow.TryAddDetectedAsync(_settings.Current, default));
        Assert.Empty(_socket.Requests);
    }

    [Fact]
    public async Task RunningSyncReplacesGreyedOutShortcutAndPreservesCustomPlay()
    {
        var gameDir = _root.CreateSubdirectory("ea-custom");
        var defaultExe = Path.Combine(gameDir.FullName, "Game.exe");
        var customExe = Path.Combine(gameDir.FullName, "CustomLauncher.exe");
        File.WriteAllBytes(defaultExe, [1, 2]);
        File.WriteAllBytes(customExe, [1, 2]);
        var seeded = SeedCommittedGreyedOut("Uninstalled", customPlayExe: customExe, customPlayArgs: "-skip");
        using var socket = new SteamArtworkRefreshTests.ScriptedSocket(
            ("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true),
            ("""{"id":2,"result":{"result":{"value":2147483650}}}""", WebSocketMessageType.Text, true));
        var workflow = CreateScriptedWorkflow(socket);

        var service = new GameDetectionService(_log);
        service.RegisterDetector(new FixedDetector(new DetectedGame
        {
            Title = seeded.Title, SourceTitle = seeded.Title,
            Platform = "EA", SourcePlatform = "EA", SourceId = seeded.SourceId,
            IsOwned = true, IsInstalled = true, IsInstalling = false,
            ExePath = defaultExe, StartDir = gameDir.FullName, LaunchArguments = ""
        }));
        await workflow.DiscoverAsync(_settings.Current, false, null, default, service);

        var runningSync = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(runningSync.Errors);
        Assert.Equal(1, runningSync.ShortcutsRemoved);
        Assert.Equal(1, runningSync.ShortcutsAdded);
        Assert.Equal(2, socket.Requests.Count);
        Assert.Contains("CustomLauncher.exe", socket.Requests[1]);
        Assert.Contains("-skip", socket.Requests[1]);

        ShortcutsVdfWriter.Write(_path, [
            ShortcutsVdfParser.Parse(_path).Single(),
            new SteamShortcut
            {
                AppId = 0x80000002, AppName = seeded.Title,
                Exe = $"\"{customExe}\"", StartDir = $"\"{gameDir.FullName}\"", LaunchOptions = "-skip", Tags = []
            }
        ]);
        _running = false;
        var closed = await workflow.SyncAsync(_settings.Current, false, default);
        Assert.Empty(closed.Errors);
        var final = Assert.Single(ShortcutsVdfParser.Parse(_path));
        Assert.Equal(0x80000002u, final.AppId);
        Assert.Contains("CustomLauncher.exe", final.Exe);
        Assert.Equal("-skip", final.LaunchOptions);
        Assert.Contains("Installed", final.Tags);
    }

    [Fact]
    public void ApplyLiveSortAsRespectsOwnershipHiddenRenamedAndUnsupportedCalls()
    {
        var game = SeedCommittedGreyedOut("Uninstalled");
        var calls = new List<(uint Id, string Title, string SortAs)>();
        var profile = new ShortcutProfile(_path);

        // 1. Sets sortas when empty
        var res = profile.ApplyLiveSortAs([game], true, (id, title, sortAs, _) =>
        {
            calls.Add((id, title, sortAs));
            return Task.FromResult(true);
        }, (_, _) => true, default);
        Assert.Equal(1, res.Updated);
        Assert.Null(res.Reason);
        Assert.Equal([(Actual, game.Title, "zzzzzzzzz " + game.Title)], calls);

        // 2. Clears owned sortas when toggled off
        var vdf = ShortcutsVdfParser.Parse(_path);
        vdf[0].SortAs = "zzzzzzzzz " + game.Title;
        ShortcutsVdfWriter.Write(_path, vdf);
        var journalText = File.ReadAllText(_path + ".steamsync.json");
        var journalDoc = System.Text.Json.Nodes.JsonNode.Parse(journalText)!.AsObject();
        journalDoc["Entries"]![Actual.ToString()]!["SortAs"] = "zzzzzzzzz " + game.Title;
        File.WriteAllText(_path + ".steamsync.json", journalDoc.ToJsonString());
        calls.Clear();
        Assert.Equal(1, profile.ApplyLiveSortAs([game], false, (id, title, sortAs, _) =>
        {
            calls.Add((id, title, sortAs));
            return Task.FromResult(true);
        }, (_, _) => true, default).Updated);
        Assert.Equal([(Actual, game.Title, "")], calls);

        // 3. Leaves user-modified sortas, hidden, and renamed shortcuts untouched
        calls.Clear();
        vdf[0].SortAs = "Custom Sort";
        ShortcutsVdfWriter.Write(_path, vdf);
        Assert.Equal(0, profile.ApplyLiveSortAs([game], true, (id, title, sortAs, _) =>
        {
            calls.Add((id, title, sortAs));
            return Task.FromResult(true);
        }, (_, _) => true, default).Updated);
        Assert.Empty(calls);

        SeedCommittedGreyedOut("Uninstalled", manualHidden: true);
        Assert.Equal(0, profile.ApplyLiveSortAs([game], true, (_, _, _, _) => Task.FromResult(true), (_, _) => true, default).Updated);
        SeedCommittedGreyedOut("Uninstalled", steamTitle: "Renamed");
        Assert.Equal(0, profile.ApplyLiveSortAs([game], true, (_, _, _, _) => Task.FromResult(true), (_, _) => true, default).Updated);

        // 4. Stops cleanly when SetShortcutSortAs returns false
        SeedCommittedGreyedOut("Uninstalled");
        var unsupported = profile.ApplyLiveSortAs([game], true, (_, _, _, _) => Task.FromResult(false), (_, _) => true, default);
        Assert.Equal(0, unsupported.Updated);
        Assert.Contains("SetShortcutSortAs", unsupported.Reason);
    }
}
