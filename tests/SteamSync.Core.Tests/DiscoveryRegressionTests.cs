using System.Text.Json;
using SteamSync.Core.Detection;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;

namespace SteamSync.Core.Tests;

public sealed class DiscoveryRegressionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("SteamSyncDiscovery-").FullName;

    private string DirectoryAt(string name) =>
        Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private GameDetectionService Scan(params IGameDetector[] detectors)
    {
        var service = new GameDetectionService(new SyncLogger(false))
        {
            IncludeUninstalledGames = true,
            CachePath = Path.Combine(_root, "cache")
        };
        foreach (var detector in detectors) service.RegisterDetector(detector);
        return service;
    }

    [Fact]
    public async Task CustomInventoryReportsEachRootSeparatelyAndRechecksRemovals()
    {
        var root = DirectoryAt("games");
        var missing = Path.Combine(_root, "missing");
        foreach (var year in new[] { 2005, 2012 })
        {
            var directory = DirectoryAt($"games/Need for Speed Most Wanted ({year})");
            File.WriteAllBytes(Path.Combine(directory, "game.exe"), [1, 2]);
            File.WriteAllBytes(Path.Combine(directory, "setup.exe"), [1, 2, 3]);
        }
        var scanner = new CustomFolderScanner([root, missing], new SyncLogger(false));
        var service = Scan(scanner);
        var games = await service.DetectAllGamesAsync();
        Assert.Equal(2, games.Count);
        Assert.NotEqual(games[0].SourceId, games[1].SourceId);
        Assert.Contains("2005", games[0].SourceTitle);
        Assert.Contains("2012", games[1].SourceTitle);
        Assert.Contains(root, service.CompletedSources);
        Assert.Contains(missing, service.IncompleteSources);
        Assert.DoesNotContain(missing, service.CompletedSources);
        Assert.All(games, game => Assert.Equal("game.exe", Path.GetFileName(game.ExePath)));

        File.Delete(games[0].ExePath!);
        Assert.Single(await service.DetectAllGamesAsync());
        Assert.Equal(1, service.CacheHits);
    }

    [Fact]
    public async Task XboxChoosesTheQualifyingApplicationEvenInGameCategory()
    {
        var folder = DirectoryAt("package");
        File.WriteAllText(Path.Combine(folder, "AppxManifest.xml"), """
            <Package xmlns="urn:package"><Properties><Category>Game</Category><DisplayName>Game</DisplayName></Properties>
            <Applications>
              <Application Id="Helper" Executable="Support.exe" />
              <Application Id="Play" Executable="GameLaunchHelper.exe" />
            </Applications></Package>
            """);
        var package = new XboxDetector.PackageInfo("Game", "Vendor.Game_123", folder);
        var service = Scan(new XboxDetector(_ => [package]));
        var game = Assert.Single(await service.DetectAllGamesAsync());
        Assert.Equal(@"shell:AppsFolder\Vendor.Game_123!Play", game.LaunchArguments);
        Assert.Equal("Vendor.Game_123!Play", game.SourceId);
        Assert.Contains("Xbox", service.CompletedSources);
        Assert.Contains("PFN=Vendor.Game_123", game.InstallArguments);
    }

    [Fact]
    public async Task EpicRetainsSameTitleProductsAndInvalidatesOnlyChangedManifest()
    {
        var manifests = DirectoryAt("Manifests");
        var install = DirectoryAt("installed");
        File.WriteAllBytes(Path.Combine(install, "game.exe"), [1]);
        void WriteItem(string id, string name) =>
            File.WriteAllText(Path.Combine(manifests, id + ".item"), JsonSerializer.Serialize(new
            {
                CatalogItemId = id, DisplayName = name, CatalogNamespace = "sandbox", AppName = "artifact" + id,
                InstallLocation = install, LaunchExecutable = "game.exe"
            }));
        WriteItem("id1", "Shared");
        WriteItem("id2", "Shared");
        var service = Scan(new EpicGamesDetector(false, _root));
        var games = await service.DetectAllGamesAsync();
        Assert.Equal(2, games.Count);
        Assert.Contains("Epic", service.CompletedSources);
        Assert.Equal(0, service.CacheHits);
        Assert.Contains(games, g => g.InstallArguments == "\"com.epicgames.launcher://apps/sandbox%3Aid1%3Aartifactid1?action=installer\"");
        var restarted = Scan(new EpicGamesDetector(false, _root));
        var cacheFile = Directory.GetFiles(restarted.CachePath!).Single();
        var lastWrite = File.GetLastWriteTimeUtc(cacheFile);
        Assert.Equal(2, (await restarted.DetectAllGamesAsync()).Count);
        Assert.Equal(2, restarted.CacheHits);
        Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(cacheFile));
        WriteItem("id2", "Renamed");
        Assert.Contains(await restarted.DetectAllGamesAsync(), g => g.SourceId == "id2" && g.Title == "Renamed");
        Assert.Equal(1, restarted.CacheHits);
        restarted.FullRescan = true;
        await restarted.DetectAllGamesAsync();
        Assert.Equal(0, restarted.CacheHits);
        File.Delete(Path.Combine(install, "game.exe"));
        Assert.Empty(await restarted.DetectAllGamesAsync());
        Assert.Contains("Epic", restarted.IncompleteSources);
    }

    [Fact]
    public async Task CorruptAndFailingSourcesCannotReconcileOrSuppressOtherSources()
    {
        var dir = DirectoryAt("Manifests");
        File.WriteAllText(Path.Combine(dir, "bad.item"), "{");
        var logger = new SyncLogger(false);
        var service = new GameDetectionService(logger) { IncludeUninstalledGames = true };
        service.RegisterDetector(new EpicGamesDetector(false, _root));
        service.RegisterDetector(new XboxDetector(_ => throw new IOException("Package read failed")));
        var licenses = DirectoryAt("License");
        File.WriteAllText(Path.Combine(licenses, "70619.dlf"), "");
        File.WriteAllText(Path.Combine(licenses, "unknown.dlf"), "");
        service.RegisterDetector(new EaAppDetector(true, _root));
        var game = Assert.Single(await service.DetectAllGamesAsync());
        Assert.Equal("Battlefield 3", game.Title);
        Assert.Equal("70619", game.SourceId);
        Assert.Contains("offerIds=70619", game.InstallArguments);
        Assert.Contains("Epic", service.IncompleteSources);
        Assert.Contains("Xbox", service.IncompleteSources);
        Assert.Empty(service.CompletedSources);
        Assert.Contains("bad.item", logger.FullLogText);
        Assert.Contains("Package read failed", logger.FullLogText);
        Assert.Contains("Unresolved EA license unknown", logger.FullLogText);
    }

    [Fact]
    public async Task ActiveDownloadOpensClientAndCompletionReusesSourceIdentity()
    {
        var dir = DirectoryAt("InstallData");
        var file = Path.Combine(dir, "game.mfst");
        var install = DirectoryAt("EA/Example");
        string manifest = $"?id=70619&title=Battlefield%203&dipinstallpath={Uri.EscapeDataString(install)}";
        File.WriteAllText(file, manifest + "&downloading=1&paused=0&jobid=active");
        var service = Scan(new EaAppDetector(true, _root));
        var game = Assert.Single(await service.DetectAllGamesAsync());
        Assert.True(game.IsInstalling);
        Assert.False(game.IsInstalled);
        Assert.DoesNotContain("autoDownload", game.LaunchArguments);
        Assert.Contains("autoDownload=1", game.InstallArguments);
        service.IncludeUninstalledGames = false;
        Assert.Empty(await service.DetectAllGamesAsync());
        File.WriteAllText(file, manifest + "&downloading=0");
        var executable = Path.Combine(install, "bf3.exe");
        File.WriteAllBytes(executable, [1]);
        var ready = Assert.Single(await service.DetectAllGamesAsync());
        Assert.Equal(game.SourceId, ready.SourceId);
        Assert.True(ready.IsInstalled);
        Assert.False(ready.IsInstalling);
        Assert.Equal(executable, ready.ExePath);
    }

    [Fact]
    public async Task CustomInventoryIgnoresLargerNestedHardwareProbes()
    {
        var root = DirectoryAt("games");
        var game = DirectoryAt("games/Uncharted");
        var bin = DirectoryAt("games/Uncharted/bin");
        var executable = Path.Combine(game, "Uncharted.exe");
        File.WriteAllBytes(executable, [1]);
        File.WriteAllBytes(Path.Combine(bin, "bb-probe.exe"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(bin, "bb-gpu-capabilities.exe"), [1, 2]);
        var service = Scan(new CustomFolderScanner([root], new SyncLogger(false)));
        Assert.Equal(executable, Assert.Single(await service.DetectAllGamesAsync()).ExePath);
    }

    [Fact]
    public async Task MissingLocalEaRegistryPathIsInformationalButInvalidPathBlocksDemotion()
    {
        DirectoryAt("InstallData");
        var detector = new EaAppDetector(false, _root);
        await detector.DetectGamesAsync();
        Assert.True(detector.CheckRegistryInstall(_root));
        Assert.False(detector.CheckRegistryInstall(Path.Combine(_root, "removed", "Game")));
        Assert.Single(detector.Notices);
        Assert.True(detector.CanReconcile);
        Assert.False(detector.CheckRegistryInstall("relative"));
        Assert.False(detector.CanReconcile);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
