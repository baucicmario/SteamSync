using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;

namespace SteamSync.Core.Tests;

public sealed class CustomMoveTests : IDisposable, ISteamProcess
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSync-CustomMove-");
    private readonly SyncLogger _log = new(false);
    private readonly BenchmarkFixture _http = new(1);
    private readonly LibraryWorkflow _workflow;
    private readonly string _vdf;
    private readonly string _journal;
    private readonly string _scanRoot;
    private readonly string _gameFolder;
    private readonly string _movedFolder;
    private bool _running = true;
    private int _stops;
    private int _launches;

    public CustomMoveTests()
    {
        _vdf = Path.Combine(_root.CreateSubdirectory("userdata/1/config").FullName, "shortcuts.vdf");
        _journal = _vdf + ".steamsync.json";
        _scanRoot = _root.CreateSubdirectory("games").FullName;
        var movedRoot = _root.CreateSubdirectory("outside").FullName;
        _gameFolder = Path.Combine(_scanRoot, "Fixture 00001");
        _movedFolder = Path.Combine(movedRoot, "Fixture 00001");
        Directory.CreateDirectory(_gameFolder);
        File.WriteAllBytes(Path.Combine(_gameFolder, "Fixture.exe"), [1, 2]);
        _workflow = new LibraryWorkflow(_root.FullName, _log, _http, this);
    }

    public bool IsRunning() => _running;

    public Task<bool> StopAsync(SyncLogger logger)
    {
        _stops++;
        _running = false;
        return Task.FromResult(true);
    }

    public bool Launch(SyncLogger logger)
    {
        _launches++;
        _running = true;
        return true;
    }

    public void Dispose()
    {
        _http.Dispose();
        _root.Delete(true);
    }

    private AppSettings Settings(bool includeUninstalled) => new()
    {
        SteamInstallPath = _root.FullName,
        SelectedProfiles = ["1"],
        SteamGridDbApiKey = "fixture",
        IncludeUninstalledGames = includeUninstalled,
        DetectEpic = false,
        DetectGog = false,
        DetectUbisoft = false,
        DetectEa = false,
        DetectBattleNet = false,
        DetectRockstar = false,
        DetectXbox = false,
        CustomScanDirectories = [_scanRoot]
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveOutHidesOrRemovesShortcutAndReturnRestoresOriginalId(bool includeUninstalled)
    {
        var settings = Settings(includeUninstalled);

        var initial = Assert.Single(await _workflow.DiscoverAsync(settings, false, null, default));
        Assert.Equal("Custom", initial.SourcePlatform);
        Assert.True(initial.IsInstalled);
        Assert.Null(initial.InstallExe);

        var first = await _workflow.SyncAsync(settings, force: true, default);
        Assert.Empty(first.Errors);
        Assert.Equal(1, _stops);
        Assert.Equal(1, _launches);
        Assert.True(_running);

        var added = Assert.Single(ShortcutsVdfParser.Parse(_vdf));
        Assert.True(added.IsManagedBySteamSync);
        Assert.False(added.IsHidden);
        Assert.Contains(SteamInjectorService.InstalledTag, added.Tags);
        var originalId = added.AppId;

        Directory.Move(_gameFolder, _movedFolder);

        var missing = Assert.Single(await _workflow.DiscoverAsync(settings, false, null, default));
        Assert.False(missing.IsInstalled);
        Assert.Null(missing.ExePath);
        Assert.Null(missing.InstallExe);
        Assert.Equal(initial.SteamAppId, missing.SteamAppId);

        var movedSync = await _workflow.SyncAsync(settings, force: true, default);
        Assert.Empty(movedSync.Errors);
        Assert.Equal(2, _stops);
        Assert.Equal(2, _launches);
        Assert.True(_running);

        var afterMove = ShortcutsVdfParser.Parse(_vdf);
        Assert.Empty(afterMove);
        Assert.DoesNotContain(originalId.ToString(), File.ReadAllText(_journal), StringComparison.Ordinal);

        Directory.Move(_movedFolder, _gameFolder);

        var returnedGame = Assert.Single(await _workflow.DiscoverAsync(settings, false, null, default));
        Assert.True(returnedGame.IsInstalled);
        Assert.Equal(initial.SteamAppId, returnedGame.SteamAppId);

        var returnSync = await _workflow.SyncAsync(settings, force: true, default);
        Assert.Empty(returnSync.Errors);
        Assert.Equal(3, _stops);
        Assert.Equal(3, _launches);
        Assert.True(_running);

        var final = Assert.Single(ShortcutsVdfParser.Parse(_vdf));
        Assert.True(final.IsManagedBySteamSync);
        Assert.False(final.IsHidden);
        Assert.Equal(originalId, final.AppId);
        Assert.Contains(SteamInjectorService.InstalledTag, final.Tags);
    }

    [Fact]
    public async Task DisconnectedRootLeavesLibraryAndShortcutUnchanged()
    {
        var settings = Settings(includeUninstalled: false);

        var initial = Assert.Single(await _workflow.DiscoverAsync(settings, false, null, default));
        var first = await _workflow.SyncAsync(settings, force: true, default);
        Assert.Empty(first.Errors);
        var added = Assert.Single(ShortcutsVdfParser.Parse(_vdf));
        var originalId = added.AppId;
        var beforeVdf = File.ReadAllBytes(_vdf);
        var beforeJournal = File.ReadAllBytes(_journal);

        Directory.Move(_scanRoot, Path.Combine(_root.FullName, "disconnected"));

        var retained = Assert.Single(await _workflow.DiscoverAsync(settings, false, null, default));
        Assert.DoesNotContain(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_scanRoot)),
            _workflow.CompletedSources, StringComparer.OrdinalIgnoreCase);
        Assert.True(retained.IsInstalled);
        Assert.Equal(initial.SteamAppId, retained.SteamAppId);
        Assert.Equal(initial.ExePath, retained.ExePath);

        var disconnectSync = await _workflow.SyncAsync(settings, force: true, default,
            completedSources: _workflow.CompletedSources);
        Assert.Empty(disconnectSync.Errors);
        Assert.Equal(0, disconnectSync.FilesWritten);
        Assert.Equal(0, disconnectSync.ShortcutsAdded);
        Assert.Equal(0, disconnectSync.ShortcutsUpdated);
        Assert.Equal(0, disconnectSync.ShortcutsRemoved);
        Assert.Equal(2, _stops);
        Assert.Equal(2, _launches);
        Assert.True(_running);
        Assert.Equal(beforeVdf, File.ReadAllBytes(_vdf));
        Assert.Equal(beforeJournal, File.ReadAllBytes(_journal));

        var current = Assert.Single(ShortcutsVdfParser.Parse(_vdf));
        Assert.True(current.IsManagedBySteamSync);
        Assert.False(current.IsHidden);
        Assert.Equal(originalId, current.AppId);
    }
}
