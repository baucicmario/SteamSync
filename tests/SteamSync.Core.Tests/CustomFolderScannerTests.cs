using SteamSync.Core.Data;
using SteamSync.Core.Detection;
using SteamSync.Core.Models;
using SteamSync.Core.Utilities;

namespace SteamSync.Core.Tests;

public class CustomFolderScannerTests
{
    [Theory]
    // Call of Duty umbrella cases
    [InlineData("Call of Duty Modern Warfare 4", "Call of Duty", "Call of Duty Modern Warfare 4")]
    [InlineData("Call of Duty 4 Modern Warfare", "Call of Duty", "Call of Duty 4 Modern Warfare")]
    [InlineData("Call of Duty Black Ops", "Call of Duty", "Call of Duty Black Ops")]
    [InlineData("Call of Duty", "Call of Duty", "Call of Duty")]
    // Folder name is a more specific superset of exe metadata
    [InlineData("The Blood of Dawnwalker", "Dawnwalker", "The Blood of Dawnwalker")]
    [InlineData("Need for Speed Most Wanted (2005)", "Need for Speed", "Need for Speed Most Wanted (2005)")]
    // Exe metadata is preferred over acronyms / numeric IDs
    [InlineData("CP2077", "Cyberpunk 2077", "Cyberpunk 2077")]
    [InlineData("1091500", "Cyberpunk 2077", "Cyberpunk 2077")]
    [InlineData("TW3", "The Witcher 3: Wild Hunt", "The Witcher 3: Wild Hunt")]
    // Matching titles modulo punctuation
    [InlineData("Avatar - Frontiers of Pandora", "Avatar: Frontiers of Pandora", "Avatar: Frontiers of Pandora")]
    // Exe metadata is null
    [InlineData("genshin impact", null, "genshin impact")]
    public void SelectBestGameTitle_SelectsAppropriateTitle(string folderTitle, string? exeTitle, string expected)
    {
        var result = CustomFolderScanner.SelectBestGameTitle(
            folderTitle,
            exeTitle,
            folderTitle,
            "C:\\Games\\test\\game.exe",
            out var reason);

        Assert.Equal(expected, result);
        Assert.NotNull(reason);
    }

    [Theory]
    [InlineData("Call of Duty", false)]
    [InlineData("Call of Duty®", false)]
    [InlineData("Call of Duty HQ", false)]
    [InlineData("Launcher", false)]
    [InlineData("Unity", false)]
    [InlineData("CrashHandler", false)]
    [InlineData("Cyberpunk 2077", true)]
    [InlineData("Avatar: Frontiers of Pandora™", true)]
    [InlineData("The Witcher 3", true)]
    public void IsUsefulMetadata_FiltersGenericLaunchersAndUmbrellas(string metadata, bool expected)
    {
        var actual = ExecutableMetadataReader.IsUsefulMetadata(metadata);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void GameRepository_Upsert_UpdatesExistingGameWhenExePathMatches()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"steamsync_test_exepath_{Guid.NewGuid():N}.db");
        try
        {
            using var db = new SteamSyncDbContext(dbPath);
            var repo = new GameRepository(db);

            // Initially detected with generic title "Call of Duty"
            var oldGame = new DetectedGame
            {
                Title = "Call of Duty",
                Platform = "Custom",
                ExePath = "E:\\_GAMES\\Regular\\Call of Duty Modern Warfare 4\\cod.exe",
                StartDir = "E:\\_GAMES\\Regular\\Call of Duty Modern Warfare 4",
                IsInstalled = true,
                IsOwned = true
            };
            repo.Upsert(oldGame);

            var retrievedOld = repo.GetByExePathAndPlatform(oldGame.ExePath, "Custom");
            Assert.NotNull(retrievedOld);
            Assert.Equal("Call of Duty", retrievedOld.Title);

            // Rescan detects refined title "Call of Duty: Modern Warfare 4"
            var updatedGame = new DetectedGame
            {
                Title = "Call of Duty: Modern Warfare 4",
                Platform = "Custom",
                ExePath = "E:\\_GAMES\\Regular\\Call of Duty Modern Warfare 4\\cod.exe",
                StartDir = "E:\\_GAMES\\Regular\\Call of Duty Modern Warfare 4",
                IsInstalled = true,
                IsOwned = true
            };
            repo.Upsert(updatedGame);

            // Should have updated the existing record, not created a duplicate
            var allGames = repo.GetAll();
            Assert.Single(allGames);
            Assert.Equal("Call of Duty: Modern Warfare 4", allGames[0].Title);
            Assert.Equal(retrievedOld.Id, allGames[0].Id);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
                File.Delete(dbPath);
        }
    }

    [Fact]
    public void GameRepository_UpsertMany_WorksCorrectly()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"steamsync_test_upsertmany_{Guid.NewGuid():N}.db");
        try
        {
            using var db = new SteamSyncDbContext(dbPath);
            var repo = new GameRepository(db);

            var games = new List<DetectedGame>
            {
                new DetectedGame { Title = "Game 1", Platform = "Custom", ExePath = "C:\\Games\\g1.exe", IsInstalled = true },
                new DetectedGame { Title = "Game 2", Platform = "Custom", ExePath = "C:\\Games\\g2.exe", IsInstalled = true },
            };

            repo.UpsertMany(games);
            var all = repo.GetAll();
            Assert.Equal(2, all.Count);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
                File.Delete(dbPath);
        }
    }

    [Theory]
    [InlineData("Call of Duty Modern Warfare 4")]
    [InlineData("UNDERDOGS")]
    public async Task CustomFolderScanner_ReadsIsolatedLibrary(string title)
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-Library-");
        try
        {
            var directory = root.CreateSubdirectory(title);
            var exe = Path.Combine(directory.FullName, "game.exe");
            using (var stream = File.Create(exe)) stream.SetLength(10_000_000);
            var scanner = new CustomFolderScanner([root.FullName], new Logging.SyncLogger(false));
            var game = Assert.Single(await scanner.DetectGamesAsync());
            Assert.Equal(title, game.Title);
            Assert.Equal(exe, game.ExePath);
        }
        finally { root.Delete(true); }
    }
}
