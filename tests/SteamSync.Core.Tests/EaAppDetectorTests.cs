using System.Text.Json;
using SteamSync.Core.Detection;
using SteamSync.Core.Models;

namespace SteamSync.Core.Tests;

public class EaAppDetectorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("SteamSyncEaTests-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string DirectoryAt(string name) =>
        Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    [Fact]
    public void Properties_ReturnExpectedPlatformAndName()
    {
        var detector = new EaAppDetector();
        Assert.Equal("EA App", detector.Name);
        Assert.Equal("EA", detector.PlatformId);
    }

    [Fact]
    public async Task DetectGamesAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var detector = new EaAppDetector();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await detector.DetectGamesAsync(cts.Token);
        });
    }

    [Fact]
    public void ProcessEaRegistryEntry_IgnoresStandaloneKeysWithoutInstallerData()
    {
        var carbonDir = DirectoryAt("Games/Need for Speed Carbon");
        var mwDir = DirectoryAt("Games/Need for Speed Most Wanted");
        File.WriteAllBytes(Path.Combine(carbonDir, "NFSC.exe"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(mwDir, "speed.exe"), [1, 2, 3]);

        var detector = new EaAppDetector(includeUninstalled: true, dataPath: _root);
        var games = new Dictionary<string, DetectedGame>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Assert.False(detector.ProcessEaRegistryEntry(games, aliases, "Need for Speed Carbon", "Need for Speed Carbon", carbonDir));
        Assert.False(detector.ProcessEaRegistryEntry(games, aliases, "Need for Speed Most Wanted", "Need for Speed Most Wanted", mwDir));
        Assert.False(detector.ProcessEaRegistryEntry(games, aliases, "Need for Speed Carbon", "Need for Speed Carbon", null));
        Assert.False(detector.ProcessEaRegistryEntry(games, aliases, "Need for Speed Most Wanted", "Need for Speed Most Wanted", Path.Combine(_root, "Missing")));

        Assert.Empty(games);
        Assert.Empty(detector.Warnings);
    }

    [Fact]
    public void ProcessEaRegistryEntry_AcceptsEaAppInstallWithInstallerDataAndAliasesContentIds()
    {
        var bf3Dir = DirectoryAt("EA Games/Battlefield 3");
        var installerDir = DirectoryAt("EA Games/Battlefield 3/__Installer");
        File.WriteAllBytes(Path.Combine(bf3Dir, "bf3.exe"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(installerDir, "installerdata.xml"), """
            <DiPManifest>
              <contentIDs>
                <contentID>70619</contentID>
                <contentID>71067</contentID>
              </contentIDs>
              <gameTitles>
                <gameTitle locale="en_US">Battlefield 3™</gameTitle>
              </gameTitles>
            </DiPManifest>
            """);

        var detector = new EaAppDetector(includeUninstalled: true, dataPath: _root);
        var games = new Dictionary<string, DetectedGame>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Assert.True(detector.ProcessEaRegistryEntry(games, aliases, "Battlefield 3", "Battlefield 3", bf3Dir));
        var game = Assert.Single(games.Values);
        Assert.Equal("70619", game.SourceId);
        Assert.Equal("Battlefield 3", game.Title);
        Assert.True(game.IsInstalled);
        Assert.Equal("70619", aliases["71067"]);
        Assert.Empty(detector.Warnings);
    }

    [Fact]
    public void ProcessEaRegistryEntry_AcceptsOriginMarkersAndNamespacedOrTitlelessInstallerXml()
    {
        var detector = new EaAppDetector(includeUninstalled: true, dataPath: _root);
        var games = new Dictionary<string, DetectedGame>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. Namespaced installerdata.xml without <gameTitles> and quoted install path.
        var bf3Dir = DirectoryAt("EA Games/Battlefield 3");
        var bf3Installer = DirectoryAt("EA Games/Battlefield 3/__Installer");
        File.WriteAllBytes(Path.Combine(bf3Dir, "bf3.exe"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(bf3Installer, "installerdata.xml"), """
            <DiPManifest xmlns="urn:ea:dip">
              <contentIDs>
                <contentID>70619</contentID>
              </contentIDs>
            </DiPManifest>
            """);
        Assert.True(detector.ProcessEaRegistryEntry(games, aliases, "Battlefield 3", "Battlefield 3™", $"\"{bf3Dir}\""));
        Assert.Contains(games.Values, g => g.SourceId == "70619" && g.Title == "Battlefield 3" && g.IsInstalled);

        // 2. Origin/EA marker without installerdata.xml (e.g. Core\Activation.dll).
        var coreDir = DirectoryAt("EA Games/Battlefield 4");
        var coreSub = DirectoryAt("EA Games/Battlefield 4/Core");
        File.WriteAllBytes(Path.Combine(coreDir, "bf4.exe"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(coreSub, "Activation64.dll"), [1]);
        Assert.True(detector.ProcessEaRegistryEntry(games, aliases, "Battlefield 4", "Battlefield 4", coreDir));
        Assert.Contains(games.Values, g => g.Title == "Battlefield 4" && g.IsInstalled);

        // 3. __Installer\Cleanup.exe without installerdata.xml.
        var cleanupDir = DirectoryAt("EA Games/Dead Space");
        var cleanupSub = DirectoryAt("EA Games/Dead Space/__Installer");
        File.WriteAllBytes(Path.Combine(cleanupDir, "DeadSpace.exe"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(cleanupSub, "Cleanup.exe"), [1]);
        Assert.True(detector.ProcessEaRegistryEntry(games, aliases, "Dead Space", "Dead Space", cleanupDir));
        Assert.Contains(games.Values, g => g.Title == "Dead Space" && g.IsInstalled);

        Assert.Empty(detector.Warnings);
    }

    [Fact]
    public async Task DetectGamesAsync_DeduplicatesAcrossManifestInstallerDataAndLicenses()
    {
        var installData = DirectoryAt("InstallData");
        var bf3Dir = DirectoryAt("InstallData/Battlefield 3");
        var installerDir = DirectoryAt("InstallData/Battlefield 3/__Installer");
        var licenses = DirectoryAt("License");
        var exePath = Path.Combine(bf3Dir, "bf3.exe");
        File.WriteAllBytes(exePath, [1, 2, 3]);
        File.WriteAllText(Path.Combine(licenses, "70619.dlf"), "");
        File.WriteAllText(Path.Combine(installerDir, "installerdata.xml"), """
            <DiPManifest>
              <contentIDs>
                <contentID>71067</contentID>
                <contentID>70619</contentID>
              </contentIDs>
              <gameTitles>
                <gameTitle locale="en_US">Battlefield 3</gameTitle>
              </gameTitles>
            </DiPManifest>
            """);
        File.WriteAllText(Path.Combine(installData, "bf3.json"), JsonSerializer.Serialize(new
        {
            displayName = "Battlefield 3",
            offerId = "Origin.OFR.50.0009999",
            contentId = "70619",
            baseInstallPath = bf3Dir
        }));
        File.WriteAllText(Path.Combine(installData, "bf3_alt.mfst"),
            $"?id=71067&title=Battlefield%203&dipinstallpath={Uri.EscapeDataString(bf3Dir)}");

        var detector = new EaAppDetector(includeUninstalled: true, dataPath: _root);
        var games = await detector.DetectGamesAsync();

        var bf3 = Assert.Single(games);
        Assert.Equal("70619", bf3.SourceId);
        Assert.Equal("Battlefield 3", bf3.Title);
        Assert.True(bf3.IsInstalled);
        Assert.Equal(exePath, bf3.ExePath);
    }

    [Fact]
    public void DeduplicateGames_CollapsesDuplicatesWhilePreservingDistinctTitlesAndEditions()
    {
        var raw = new List<DetectedGame>
        {
            new() { Platform = "EA", SourceId = "path:C:\\Games\\BF3", Title = "Battlefield 3", IsOwned = true, IsInstalled = true, ExePath = @"c:\games\bf3\BF3.exe" },
            new() { Platform = "EA", SourceId = "70619", Title = "Battlefield 3", IsOwned = true, IsInstalled = true, ExePath = @"C:\Games\BF3\bf3.exe" },
            new() { Platform = "EA", SourceId = "Battlefield 3", Title = "Battlefield 3", IsOwned = true, IsInstalled = false },
            new() { Platform = "EA", SourceId = "OFB-EAST:999999", Title = "Battlefield 3™", IsOwned = true, IsInstalled = false },
            new() { Platform = "EA", SourceId = "Origin.OFR.50.0008888", Title = "Titanfall 2", IsOwned = true, IsInstalled = false },
            new() { Platform = "EA", SourceId = "1039093", Title = "Titanfall 2", IsOwned = true, IsInstalled = false },
            new() { Platform = "EA", SourceId = "Titanfall 2", Title = "Titanfall 2", IsOwned = true, IsInstalled = false },
            new() { Platform = "EA", SourceId = "OFB-EAST:51582", Title = "Dragon Age: Origins", IsOwned = true, IsInstalled = false },
            new() { Platform = "EA", SourceId = "Origin.OFR.50.0001535", Title = "Dragon Age: Origins - Ultimate Edition", IsOwned = true, IsInstalled = false },
            new() { Platform = "EA", SourceId = "mw2005", Title = "Need for Speed Most Wanted (2005)", IsOwned = true, IsInstalled = false },
            new() { Platform = "EA", SourceId = "mw2012", Title = "Need for Speed Most Wanted (2012)", IsOwned = true, IsInstalled = false },
        };

        var result = EaAppDetector.DeduplicateGames(raw);
        Assert.Equal(6, result.Count);
        Assert.Single(result, g => g.Title == "Battlefield 3" && g.SourceId == "70619" && g.IsInstalled);
        Assert.Single(result, g => g.Title == "Titanfall 2" && g.SourceId == "1039093" && !g.IsInstalled);
        Assert.Contains(result, g => g.SourceId == "OFB-EAST:51582");
        Assert.Contains(result, g => g.SourceId == "Origin.OFR.50.0001535");
        Assert.Contains(result, g => g.SourceId == "mw2005");
        Assert.Contains(result, g => g.SourceId == "mw2012");
    }
}
