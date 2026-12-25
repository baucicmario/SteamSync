using System.Text.Json;
using SteamSync.Core.Detection;

namespace SteamSync.Core.Tests;

public sealed class EpicGamesDetectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SteamSync.EpicTests." + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private string DirectoryAt(params string[] parts)
    {
        var path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    private void WriteV2Catalog(params object[] entries)
    {
        var dir = DirectoryAt("cache", "prod");
        var items = new Dictionary<string, object>();
        foreach (var entry in entries)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(entry));
            var id = doc.RootElement.GetProperty("id").GetString()!;
            items[id] = new { item = entry, expiresAt = 9999999999L, cachedAt = 1000L };
        }
        File.WriteAllText(Path.Combine(dir, "catalog-cache.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            locale = "en-US",
            items
        }));
    }

    private void WriteJournal(params string[] lines)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllLines(Path.Combine(_root, "installations.jsonl"), lines);
    }

    [Fact]
    public void Properties_ReturnExpectedPlatformAndName()
    {
        var detector = new EpicGamesDetector();
        Assert.Equal("Epic Games", detector.Name);
        Assert.Equal("Epic", detector.PlatformId);
    }

    [Fact]
    public async Task DetectGamesAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var detector = new EpicGamesDetector();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await detector.DetectGamesAsync(cts.Token);
        });
    }

    [Fact]
    public async Task DetectGamesAsync_MissingLegacyAndEglv2Inventory_FailsClosed()
    {
        WriteV2Catalog(new
        {
            id = "cat1",
            title = "Catalog Only Game",
            @namespace = "ns1",
            categories = new[] { new { path = "games" } },
            releaseInfo = new[] { new { appId = "CatApp", platform = new[] { "Windows" } } }
        });

        var detector = new EpicGamesDetector(includeUninstalled: false, dataPath: _root);
        var games = await detector.DetectGamesAsync();

        Assert.Empty(games);
        Assert.False(detector.CanReconcile);
        Assert.Contains(detector.Notices, n => n.Contains("No Epic inventory found", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DetectGamesAsync_Eglv2JournalAndCatalog_DetectsLatestValidRecordAndFiltersNonGames()
    {
        var install = DirectoryAt("Games", "MyCoolGame");
        File.WriteAllBytes(Path.Combine(install, "old.exe"), [1]);
        File.WriteAllBytes(Path.Combine(install, "new.exe"), [1]);
        var fabDir = DirectoryAt("Games", "FabAsset");
        File.WriteAllBytes(Path.Combine(fabDir, "asset.exe"), [1]);
        var dlcDir = DirectoryAt("Games", "DlcPack");
        File.WriteAllBytes(Path.Combine(dlcDir, "dlc.exe"), [1]);
        var ueDir = DirectoryAt("Games", "EngineTool");
        File.WriteAllBytes(Path.Combine(ueDir, "ue.exe"), [1]);

        WriteV2Catalog(
            new
            {
                id = "item-1",
                title = "My Cool Game",
                @namespace = "sandbox1",
                categories = new[] { new { path = "games" } },
                releaseInfo = new[] { new { appId = "CoolApp", platform = new[] { "Windows" } } }
            },
            new
            {
                id = "ue-item",
                title = "Engine Tool",
                @namespace = "ue",
                categories = new[] { new { path = "games" } }
            },
            new
            {
                id = "uninstalled-1",
                title = "Owned Later",
                @namespace = "sandbox2",
                categories = new[] { new { path = "games" } },
                releaseInfo = new[] { new { appId = "LaterApp", platform = new[] { "Windows" } } }
            }
        );

        WriteJournal(
            JsonSerializer.Serialize(new { version = 1 }),
            // Newer timestamp appears earlier in file to verify writtenAt precedence.
            JsonSerializer.Serialize(new
            {
                installationId = "inst-1",
                itemId = "item-1",
                @namespace = "sandbox1",
                artifactId = "CoolApp",
                platform = "Windows",
                dir = install,
                launchExecutable = "new.exe",
                complete = true,
                writtenAt = "2026-12-20T12:00:00Z"
            }),
            JsonSerializer.Serialize(new
            {
                installationId = "inst-1",
                itemId = "item-1",
                @namespace = "sandbox1",
                artifactId = "CoolApp",
                platform = "Windows",
                dir = install,
                launchExecutable = "old.exe",
                complete = true,
                writtenAt = "2026-12-19T12:00:00Z"
            }),
            // Filtered: Fab asset
            JsonSerializer.Serialize(new
            {
                installationId = "inst-fab",
                itemId = "fab-1",
                dir = fabDir,
                launchExecutable = "asset.exe",
                complete = true,
                isFab = true
            }),
            // Filtered: sub-component with parentInstallationId
            JsonSerializer.Serialize(new
            {
                installationId = "inst-child",
                parentInstallationId = "inst-1",
                itemId = "child-1",
                dir = dlcDir,
                launchExecutable = "dlc.exe",
                complete = true
            }),
            // Filtered: dependent artifact
            JsonSerializer.Serialize(new
            {
                installationId = "inst-dep",
                itemId = "dep-1",
                artifactId = "DlcArt",
                mainArtifactId = "CoolApp",
                dir = dlcDir,
                launchExecutable = "dlc.exe",
                complete = true
            }),
            // Filtered: catalog rejected namespace
            JsonSerializer.Serialize(new
            {
                installationId = "inst-ue",
                itemId = "ue-item",
                @namespace = "ue",
                dir = ueDir,
                launchExecutable = "ue.exe",
                complete = true
            }),
            // Filtered: non-Windows platform
            JsonSerializer.Serialize(new
            {
                installationId = "inst-mac",
                itemId = "mac-1",
                platform = "Mac",
                dir = install,
                launchExecutable = "new.exe",
                complete = true
            })
        );

        var installedOnly = new EpicGamesDetector(includeUninstalled: false, dataPath: _root);
        var games = await installedOnly.DetectGamesAsync();

        var game = Assert.Single(games);
        Assert.Equal("item-1", game.SourceId);
        Assert.Equal("My Cool Game", game.Title);
        Assert.True(game.IsInstalled);
        Assert.Equal(Path.Combine(install, "new.exe"), game.ExePath);
        Assert.Equal("\"com.epicgames.launcher://apps/sandbox1%3Aitem-1%3ACoolApp?action=installer\"", game.InstallArguments);
        Assert.True(installedOnly.CanReconcile);

        var withUninstalled = new EpicGamesDetector(includeUninstalled: true, dataPath: _root);
        var allGames = await withUninstalled.DetectGamesAsync();
        Assert.Equal(2, allGames.Count);
        Assert.Contains(allGames, g => g.SourceId == "uninstalled-1" && !g.IsInstalled && g.IsOwned && g.Title == "Owned Later");
        Assert.True(withUninstalled.CanReconcile);
    }

    [Fact]
    public async Task DetectGamesAsync_Eglv2IncompleteCorruptAndTraversal_FailClosed()
    {
        var install = DirectoryAt("Games", "ValidGame");
        File.WriteAllBytes(Path.Combine(install, "game.exe"), [1]);

        WriteJournal(
            JsonSerializer.Serialize(new { version = 1 }),
            "{not-valid-json",
            JsonSerializer.Serialize(new
            {
                installationId = "inst-valid",
                itemId = "valid-1",
                @namespace = "ns",
                artifactId = "ValidArt",
                dir = install,
                launchExecutable = "game.exe",
                complete = true,
                writtenAt = "2026-12-20T10:00:00Z"
            }),
            JsonSerializer.Serialize(new
            {
                installationId = "inst-incomplete",
                itemId = "inc-1",
                dir = install,
                launchExecutable = "game.exe",
                complete = false
            }),
            JsonSerializer.Serialize(new
            {
                installationId = "inst-traversal",
                itemId = "trav-1",
                dir = install,
                launchExecutable = "..\\outside.exe",
                complete = true
            })
        );

        var detector = new EpicGamesDetector(includeUninstalled: false, dataPath: _root);
        var games = await detector.DetectGamesAsync();

        var game = Assert.Single(games);
        Assert.Equal("valid-1", game.SourceId);
        Assert.Equal("ValidGame", game.Title);
        Assert.False(detector.CanReconcile);
        Assert.Contains(detector.Warnings, w => w.Contains("Cannot parse", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(detector.Warnings, w => w.Contains("incomplete", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(detector.Warnings, w => w.Contains("outside installation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DetectGamesAsync_Eglv2EmptyJournalWithHeader_AllowsReconciliation()
    {
        WriteJournal(JsonSerializer.Serialize(new { version = 1 }));

        var detector = new EpicGamesDetector(includeUninstalled: false, dataPath: _root);
        var games = await detector.DetectGamesAsync();

        Assert.Empty(games);
        Assert.True(detector.CanReconcile);
    }

    [Fact]
    public async Task DetectGamesAsync_Eglv2UnsupportedCatalogFormat_WarnsAndFailsClosed()
    {
        var dir = DirectoryAt("cache", "prod");
        File.WriteAllText(Path.Combine(dir, "catalog-cache.json"), """{"unexpected":true}""");

        var detector = new EpicGamesDetector(includeUninstalled: true, dataPath: _root);
        var games = await detector.DetectGamesAsync();

        Assert.Empty(games);
        Assert.False(detector.CanReconcile);
        Assert.Contains(detector.Warnings, w => w.Contains("Unsupported Epic catalog cache format", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DetectGamesAsync_Eglv2IncompleteWithAbsentFiles_AllowsReconciliationAndReturnsUninstalled()
    {
        var emptyDir = DirectoryAt("Games", "RemovedEmpty");
        var missingDir = Path.Combine(_root, "Games", "RemovedMissing");
        var installedDir = DirectoryAt("Games", "StillInstalled");
        File.WriteAllBytes(Path.Combine(installedDir, "game.exe"), [1]);

        WriteV2Catalog(
            new
            {
                id = "abzu-id",
                title = "ABZÛ",
                @namespace = "ns-abzu",
                categories = new[] { new { path = "games" } }
            },
            new
            {
                id = "aer-id",
                title = "AER Memories of Old",
                @namespace = "ns-aer",
                categories = new[] { new { path = "games" } }
            },
            new
            {
                id = "among-us-id",
                title = "Among Us",
                @namespace = "ns-among",
                categories = new[] { new { path = "games" } }
            },
            new
            {
                id = "kept-id",
                title = "Still Installed",
                @namespace = "ns-kept",
                categories = new[] { new { path = "games" } }
            }
        );

        WriteJournal(
            JsonSerializer.Serialize(new { version = 1 }),
            JsonSerializer.Serialize(new
            {
                installationId = "inst-missing",
                itemId = "abzu-id",
                dir = missingDir,
                launchExecutable = "abzu.exe",
                complete = false
            }),
            JsonSerializer.Serialize(new
            {
                installationId = "inst-empty",
                itemId = "aer-id",
                dir = emptyDir,
                launchExecutable = "aer.exe",
                complete = false
            }),
            JsonSerializer.Serialize(new
            {
                installationId = "inst-nodir",
                itemId = "among-us-id",
                complete = false
            }),
            JsonSerializer.Serialize(new
            {
                installationId = "inst-kept",
                itemId = "kept-id",
                dir = installedDir,
                launchExecutable = "game.exe",
                complete = true
            })
        );

        var detector = new EpicGamesDetector(includeUninstalled: true, dataPath: _root);
        var games = await detector.DetectGamesAsync();

        Assert.True(detector.CanReconcile);
        Assert.Empty(detector.Warnings);
        Assert.Equal(4, games.Count);
        Assert.Contains(games, g => g.SourceId == "abzu-id" && !g.IsInstalled && g.IsOwned);
        Assert.Contains(games, g => g.SourceId == "aer-id" && !g.IsInstalled && g.IsOwned);
        Assert.Contains(games, g => g.SourceId == "among-us-id" && !g.IsInstalled && g.IsOwned);
        Assert.Contains(games, g => g.SourceId == "kept-id" && g.IsInstalled);
    }

    [Fact]
    public async Task DetectGamesAsync_Eglv2IncompleteWithInvalidPath_StillBlocksReconciliation()
    {
        WriteJournal(
            JsonSerializer.Serialize(new { version = 1 }),
            JsonSerializer.Serialize(new
            {
                installationId = "inst-relative",
                itemId = "rel-1",
                dir = "relative/path",
                launchExecutable = "game.exe",
                complete = false
            })
        );

        var detector = new EpicGamesDetector(includeUninstalled: false, dataPath: _root);
        var games = await detector.DetectGamesAsync();

        Assert.Empty(games);
        Assert.False(detector.CanReconcile);
        Assert.Contains(detector.Warnings, w => w.Contains("incomplete", StringComparison.OrdinalIgnoreCase));
    }
}
