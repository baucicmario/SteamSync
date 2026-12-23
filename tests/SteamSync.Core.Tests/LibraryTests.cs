using Microsoft.Data.Sqlite;
using SteamSync.Core.Data;
using SteamSync.Core.Models;
using SteamSync.UI.ViewModels;

namespace SteamSync.Core.Tests;

public sealed class LibraryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSync-Library-");
    private string Database => Path.Combine(_root.FullName, "library.db");
    public void Dispose() => _root.Delete(true);

    private static DetectedGame Game(string id, bool installed = true) => new()
    {
        SourceId = id, Title = "Need for Speed Most Wanted", Platform = "GOG", IsOwned = true,
        IsInstalled = installed, InstallExe = "explorer.exe", InstallArguments = $"goggalaxy://openGameView/{id}",
        ExePath = installed ? $@"C:\Games\{id}\game.exe" : "explorer.exe",
        LaunchArguments = installed ? "" : $"goggalaxy://openGameView/{id}"
    };

    [Fact]
    public void RescanDropsStaleVrAndSelectionKeepsLocalEvidenceSeparateFromStore()
    {
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        var game = Game("1");
        game.IsVR = true;
        game.AutoVR = true;
        repo.Upsert(game);
        repo.Reconcile([Game("1")], ["GOG"]);
        var current = Assert.Single(repo.GetAll());
        Assert.False(current.IsVR);
        Assert.Null(current.AutoVR);
        current.StoreChecked = true;
        current.OfficialSteamAppId = 12;
        current.AutoVR = false;
        repo.Update(current);
        var local = Game("1");
        local.LaunchArguments = "-openxr";
        repo.Reconcile([local], ["GOG"]);
        repo.SavePreferences([(current.Id, false, null)]);
        Assert.True(Assert.Single(repo.GetAll()).IsVR);
        repo.Reconcile([Game("1")], ["GOG"]);
        Assert.False(Assert.Single(repo.GetAll()).IsVR);
    }

    [Fact]
    public void StaleMediaAndEditorCannotUndoMoreRecentChanges()
    {
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        var game = Game("1");
        repo.Upsert(game);
        var stale = repo.GetById(game.Id)!;
        game.SetGridMatch(123);
        repo.Update(game);
        repo.SavePreferences([(game.Id, false, true)]);
        stale.SteamGridDbId = 456;
        stale.ArtworkCached = true;
        Assert.Throws<InvalidOperationException>(() => repo.SaveMediaResults([stale]));
        var saved = repo.GetById(game.Id)!;
        Assert.Equal(123, saved.ManualMatchId);
        Assert.Equal(123, saved.SteamGridDbId);
        Assert.False(saved.IsSelected);
        Assert.True(saved.ManualVR);
        Assert.False(saved.ArtworkCached);

        var editor = repo.GetById(game.Id)!;
        saved.StoreChecked = true;
        saved.OfficialSteamAppId = 77;
        repo.SaveMediaResults([saved]);
        editor.Title = "Stale edit";
        Assert.Throws<InvalidOperationException>(() => repo.Update(editor));
        Assert.Equal(77u, repo.GetById(game.Id)!.OfficialSteamAppId);
    }

    [Fact]
    public void LegacyBlankArgumentsDoNotIdentifyUninstalledEdition()
    {
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        var first = Game("old", false);
        first.SetGridMatch(123);
        repo.Upsert(first);
        using var command = db.Connection.CreateCommand();
        command.CommandText = "UPDATE Games SET SourceId='', LaunchArguments='', LastSynced='bad', RetryAfterUtc='bad'";
        command.ExecuteNonQuery();
        var next = Game("new", false);
        next.LaunchArguments = "";
        repo.Upsert(next);
        var saved = repo.GetById(first.Id)!;
        Assert.Null(saved.LastSynced);
        Assert.Null(saved.RetryAfterUtc);
        Assert.Equal(123, saved.ManualMatchId);
        Assert.NotEqual(first.Id, next.Id);
        Assert.Null(next.ManualMatchId);
        saved.Title = "Recovered";
        repo.Update(saved);
        Assert.Equal("Recovered", repo.GetById(first.Id)!.Title);
    }

    [Fact]
    public void ReconcilePrefersInstalledAndRejectsSharedIdsWithoutPartialChanges()
    {
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        var installed = Game("a");
        installed.SteamAppId = 72;
        repo.Reconcile([Game("A", false), installed], ["GOG"]);
        Assert.True(Assert.Single(repo.GetAll()).IsInstalled);
        var conflict = Game("b");
        conflict.SteamAppId = 72;
        Assert.Throws<InvalidDataException>(() => repo.UpsertMany([Game("c"), conflict]));
        Assert.Equal(72u, Assert.Single(repo.GetAll()).SteamAppId);
    }

    [Fact]
    public void UnscannedCustomRootDoesNotImplyFolderMove()
    {
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        var a = Game("a");
        var b = Game("b");
        a.Platform = b.Platform = "Custom";
        a.SourceScope = @"C:\A";
        b.SourceScope = @"C:\B";
        repo.Upsert(a);
        repo.Reconcile([b], [b.SourceScope], [a.SourceScope]);
        Assert.True(b.IsSelected);
        Assert.False(b.NeedsMatchReview);
        Assert.True(repo.GetById(a.Id)!.IsInstalled);
    }

    [Fact]
    public void EditionCorrectionSurvivesRestartRescanAndInstall()
    {
        var a = Game("2005", false);
        var b = Game("2012", false);
        using (var context = new SteamSyncDbContext(Database))
        {
            var repo = new GameRepository(context);
            repo.UpsertMany([a, b]);
            Assert.NotEqual(a.SteamAppId, b.SteamAppId);
            var editor = new EditGameViewModel(a) { Title = "Most Wanted (2005)", SteamGridDbIdText = "777", IsVR = true };
            editor.SaveCommand.Execute(null);
            a.IsSelected = false;
            repo.Update(a);
        }

        using var reopened = new SteamSyncDbContext(Database);
        var library = new GameRepository(reopened);
        library.Reconcile([Game("2005"), Game("2012", false)], ["GOG"]);
        var saved = library.GetById(a.Id)!;
        Assert.Equal(2, library.GetAll().Count);
        Assert.True(saved.IsInstalled);
        Assert.Equal(Game("2005").ExePath, saved.ExePath);
        Assert.Equal("Most Wanted (2005)", saved.Title);
        Assert.Equal("Need for Speed Most Wanted", saved.SourceTitle);
        Assert.True(saved.ManualVR);
        Assert.Equal(777, saved.ManualMatchId);
        Assert.Equal(a.SteamAppId, saved.SteamAppId);
        Assert.False(saved.IsSelected);
        var other = library.GetById(b.Id)!;
        Assert.Equal(b.LaunchArguments, other.LaunchArguments);
        Assert.Null(other.ManualMatchId);
        Assert.Equal(b.SteamAppId, other.SteamAppId);
    }

    [Fact]
    public void OnlyCompleteSourcesCanDemotePriorInstalls()
    {
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        var first = Game("1");
        repo.Upsert(first);
        repo.Reconcile([], []);
        repo.Reconcile([Game("1", false)], [], ["GOG"]);
        Assert.True(repo.GetById(first.Id)!.IsInstalled);
        repo.Reconcile([], ["GOG"]);
        var absent = repo.GetById(first.Id)!;
        Assert.False(absent.IsInstalled);
        Assert.Equal(first.InstallArguments, absent.LaunchArguments);
        repo.Reconcile([Game("1")], ["GOG"]);
        Assert.Equal(first.SteamAppId, Assert.Single(repo.GetAll()).SteamAppId);
    }

    [Fact]
    public void UnchangedScanDoesNotWriteRows()
    {
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        using var changes = db.Connection.CreateCommand();
        changes.CommandText = "SELECT total_changes()";
        repo.Upsert(Game("1"));
        var before = changes.ExecuteScalar();
        repo.Upsert(Game("1"));
        Assert.Equal(before, changes.ExecuteScalar());
    }

    [Fact]
    public async Task BriefWriterContentionAllowsQueuedPreferenceWrite()
    {
        using var db = new SteamSyncDbContext(Database);
        var game = Game("1");
        new GameRepository(db).Upsert(game);
        using var second = new SteamSyncDbContext(Database);
        using var transaction = db.Connection.BeginTransaction();
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() =>
        {
            starting.SetResult();
            new GameRepository(second).SavePreferences([(game.Id, false, true)]);
        });
        await starting.Task;
        await Task.Delay(150);
        var queued = !writer.IsCompleted;
        transaction.Commit();
        await writer;
        Assert.True(queued);
        Assert.False(new GameRepository(db).GetById(game.Id)!.IsSelected);
    }

    [Fact]
    public void LegacyWithoutVrColumnsMigratesOnceAndKeepsShortcutIdentity()
    {
        using (var old = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            old.Open();
            using var create = old.CreateCommand();
            create.CommandText = """
                CREATE TABLE Games (Id INTEGER PRIMARY KEY, Title TEXT, Platform TEXT, IsInstalled INTEGER,
                    IsOwned INTEGER, ExePath TEXT, StartDir TEXT, LaunchArguments TEXT, SteamAppId INTEGER,
                    SteamGridDbId INTEGER, ArtworkCached INTEGER, IconPath TEXT, LastSynced TEXT,
                    CreatedAt TEXT, UpdatedAt TEXT);
                INSERT INTO Games VALUES(21,'Custom name','GOG',1,1,'C:\Games\1\game.exe',null,'',
                    3250000000,73,0,null,null,null,null);
                INSERT INTO Games (Id,LastSynced) VALUES(22,'invalid');
                """;
            create.ExecuteNonQuery();
        }
        using (var db = new SteamSyncDbContext(Database))
            new GameRepository(db).Reconcile([Game("1")], ["GOG"]);
        using var reopened = new SteamSyncDbContext(Database);
        var rows = new GameRepository(reopened).GetAll();
        Assert.Equal(2, rows.Count);
        var incomplete = rows.Single(g => g.Id == 22);
        Assert.False(incomplete.ManualTitle);
        Assert.Empty(incomplete.SourcePlatform);
        Assert.Null(incomplete.LastSynced);
        var game = rows.Single(g => g.Id == 21);
        Assert.Equal(21, game.Id);
        Assert.Equal("Custom name", game.Title);
        Assert.Equal(3250000000u, game.SteamAppId);
        Assert.Equal(73, game.SteamGridDbId);
    }

    [Fact]
    public void FutureVersionIsRejected()
    {
        using (var db = new SteamSyncDbContext(Database))
        {
            using var command = db.Connection.CreateCommand();
            command.CommandText = "PRAGMA user_version=999";
            command.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => new SteamSyncDbContext(Database));
    }

    [Fact]
    public void LegacyInstalledGogAndUbisoftRows_AreAdoptedWithoutDuplication()
    {
        using (var db = new SteamSyncDbContext(Database))
        {
            using var insert = db.Connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO Games (Title, Platform, SourcePlatform, SourceId, SourceTitle, IsInstalled, IsOwned,
                    ExePath, LaunchArguments, SteamAppId, SteamGridDbId, ArtworkCached)
                VALUES
                    ('Assassin''s Creed Odyssey', 'Ubisoft', 'Ubisoft', '', 'Assassin''s Creed Odyssey', 1, 1,
                     'D:/Games/Odyssey/ACOdyssey_plus.exe', 'uplay://launch/5059/0', 3420660540, 26179, 1),
                    ('Cyberpunk 2077', 'GOG', 'GOG', '', 'Cyberpunk 2077', 1, 1,
                     'E:\Games\Cyberpunk 2077\REDprelauncher.exe', '1423049311', 4107641258, 5209422, 0);
                """;
            insert.ExecuteNonQuery();

            var repo = new GameRepository(db);
            repo.Reconcile([
                new DetectedGame
                {
                    Title = "Assassin's Creed Odyssey", Platform = "Ubisoft", SourceId = "5059",
                    IsOwned = true, IsInstalled = true, ExePath = @"C:\WINDOWS\explorer.exe",
                    LaunchArguments = "\"uplay://launch/5059/0\"", InstallArguments = "\"uplay://install/5059\""
                },
                new DetectedGame
                {
                    Title = "Cyberpunk 2077", Platform = "GOG", SourceId = "1423049311",
                    IsOwned = true, IsInstalled = true, ExePath = @"E:\Games\Cyberpunk 2077\REDprelauncher.exe",
                    LaunchArguments = "", InstallArguments = "\"goggalaxy://openGameView/1423049311\""
                }
            ], ["Ubisoft", "GOG"]);

            var all = repo.GetAll();
            Assert.Equal(2, all.Count);
            var odyssey = all.Single(g => g.SourceId == "5059");
            Assert.Equal(3420660540u, odyssey.SteamAppId);
            Assert.Equal(26179, odyssey.SteamGridDbId);
            var cyberpunk = all.Single(g => g.SourceId == "1423049311");
            Assert.Equal(4107641258u, cyberpunk.SteamAppId);
            Assert.Equal(5209422, cyberpunk.SteamGridDbId);
        }
    }

    [Fact]
    public void UpgradeRetriesOnlyUnresolvedAutomaticMatchesOnce()
    {
        var unmatched = Game("1");
        var manual = Game("2");
        var matched = Game("3");
        unmatched.MatchChecked = manual.MatchChecked = matched.MatchChecked = true;
        manual.ManualMatchId = 42;
        matched.SteamGridDbId = 73;
        using (var db = new SteamSyncDbContext(Database))
        {
            new GameRepository(db).UpsertMany([unmatched, manual, matched]);
            using var command = db.Connection.CreateCommand();
            command.CommandText = "ALTER TABLE Games DROP COLUMN ManualInstall; PRAGMA user_version=1;";
            command.ExecuteNonQuery();
        }

        using (var db = new SteamSyncDbContext(Database))
        {
            var repo = new GameRepository(db);
            Assert.False(repo.GetById(unmatched.Id)!.MatchChecked);
            Assert.True(repo.GetById(manual.Id)!.MatchChecked);
            Assert.Equal(42, repo.GetById(manual.Id)!.ManualMatchId);
            Assert.True(repo.GetById(matched.Id)!.MatchChecked);
            Assert.Equal(73, repo.GetById(matched.Id)!.SteamGridDbId);
            var retried = repo.GetById(unmatched.Id)!;
            retried.MatchChecked = true;
            repo.Update(retried);
        }
        using var reopened = new SteamSyncDbContext(Database);
        Assert.True(new GameRepository(reopened).GetById(unmatched.Id)!.MatchChecked);
    }

    [Fact]
    public void InstallOverrideSurvivesPlayRescanAndUninstall()
    {
        var game = Game("77", false);
        using (var db = new SteamSyncDbContext(Database))
        {
            var repo = new GameRepository(db);
            repo.Upsert(game);
            var editor = new EditGameViewModel(game) { LaunchArguments = "custom install" };
            editor.SaveCommand.Execute(null);
            repo.Update(game);
        }

        using var reopened = new SteamSyncDbContext(Database);
        var library = new GameRepository(reopened);
        library.Reconcile([Game("77")], ["GOG"]);
        Assert.Equal(Game("77").ExePath, library.GetById(game.Id)!.ExePath);
        library.Reconcile([], ["GOG"]);
        Assert.Equal("custom install", library.GetById(game.Id)!.LaunchArguments);
        library.Reconcile([Game("77", false)], ["GOG"]);
        Assert.Equal("custom install", library.GetById(game.Id)!.LaunchArguments);
    }

    [Fact]
    public void TitleOnlyEditDoesNotPinTheOldPlayCommand()
    {
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        var game = Game("88");
        repo.Upsert(game);
        var edit = new EditGameViewModel(game) { Title = "Custom name" };
        edit.SaveCommand.Execute(null);
        Assert.False(game.ManualLaunch);
        repo.Update(game);
        var moved = Game("88");
        moved.ExePath = @"D:\Moved\Game.exe";
        repo.Upsert(moved);
        Assert.Equal(moved.ExePath, repo.GetById(game.Id)!.ExePath);
    }

    [Fact]
    public void PossibleCustomMoveKeepsBothRecordsAndWaitsForExplicitSelection()
    {
        static DetectedGame Custom(string directory) => new()
        {
            Title = "Example", Platform = "Custom", SourceScope = @"C:\Games",
            SourceId = directory, IsOwned = true, IsInstalled = true, ExePath = Path.Combine(directory, "Game.exe")
        };
        using var db = new SteamSyncDbContext(Database);
        var repo = new GameRepository(db);
        var original = Custom(@"C:\Games\Original");
        original.ManualMatchId = 99;
        repo.Upsert(original);
        var moved = Custom(@"C:\Games\New");
        var warnings = new List<string>();
        repo.Reconcile([moved], [original.SourceScope], report: warnings.Add);
        Assert.Single(warnings);
        Assert.Equal(2, repo.GetAll().Count);
        Assert.Equal(99, repo.GetById(original.Id)!.ManualMatchId);
        Assert.Null(moved.ManualMatchId);
        Assert.False(moved.IsSelected);
        Assert.True(moved.NeedsMatchReview);
        moved.IsSelected = true;
        repo.Update(moved);
        repo.Reconcile([Custom(moved.SourceId)], [original.SourceScope]);
        Assert.True(repo.GetById(moved.Id)!.IsSelected);
    }
}
