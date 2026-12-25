using System.Text.Json;
using SteamSync.Core.Data;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;
using SteamSync.Core.Utilities;
using SteamSync.UI.ViewModels;
using Xunit;

namespace SteamSync.Core.Tests;

public sealed class GamePrioritizerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSync-Priority-");
    private readonly SyncLogger _log = new(false);

    public void Dispose() => _root.Delete(true);

    private static DetectedGame Game(string title, string platform, string id, bool installed = true, bool owned = true, bool selected = true) => new()
    {
        Title = title,
        Platform = platform,
        SourcePlatform = platform,
        SourceScope = platform,
        SourceId = id,
        SourceTitle = title,
        IsInstalled = installed,
        IsOwned = owned,
        IsSelected = selected,
        ExePath = $@"C:\Games\{platform}\{id}.exe"
    };

    [Fact]
    public void DefaultPriorityOrderMatchesSpecification()
    {
        var settings = new AppSettings();
        Assert.True(settings.PrioritiseLaunchers);
        Assert.Equal(["GOG", "Ubisoft", "EA", "BattleNet", "Rockstar", "Epic", "Xbox"], settings.LauncherPriority);
    }

    [Fact]
    public void NormalizeLauncherPriorityHandlesMissingDuplicatesAndUnknowns()
    {
        Assert.Equal(AppSettings.DefaultLauncherPriority, AppSettings.NormalizeLauncherPriority(null));
        Assert.Equal(AppSettings.DefaultLauncherPriority, AppSettings.NormalizeLauncherPriority([]));

        var normalized = AppSettings.NormalizeLauncherPriority(["epic", "UNKNOWN", "EPIC", "", "ubisoft", "gog"]);
        Assert.Equal(["Epic", "Ubisoft", "GOG", "EA", "BattleNet", "Rockstar", "Xbox"], normalized);
    }

    [Fact]
    public void SettingsStorePersistsPriorityAndDefaultsLegacyFiles()
    {
        var path = Path.Combine(_root.FullName, "settings.json");
        File.WriteAllText(path, """{"SteamGridDbApiKey":"fixture"}""");

        var legacy = new SettingsStore(path);
        Assert.Null(legacy.LoadError);
        Assert.True(legacy.Current.PrioritiseLaunchers);
        Assert.Equal(AppSettings.DefaultLauncherPriority, legacy.Current.LauncherPriority);

        legacy.Save(s =>
        {
            s.PrioritiseLaunchers = false;
            s.LauncherPriority = ["Epic", "GOG", "Ubisoft", "EA", "BattleNet", "Rockstar", "Xbox"];
        });

        var reloaded = new SettingsStore(path);
        Assert.False(reloaded.Current.PrioritiseLaunchers);
        Assert.Equal(["Epic", "GOG", "Ubisoft", "EA", "BattleNet", "Rockstar", "Xbox"], reloaded.Current.LauncherPriority);

        File.WriteAllText(path, """{"CustomScanDirectories":["relative"]}""");
        var corrupt = new SettingsStore(path);
        Assert.NotNull(corrupt.LoadError);
        Assert.Throws<InvalidOperationException>(() => corrupt.Save(s => s.PrioritiseLaunchers = false));
    }

    [Theory]
    [InlineData("Assassin's Creed Syndicate", "Assassin's Creed: Syndicate")]
    [InlineData("Assassin's Creed Syndicate", "Assassins Creed - Syndicate™")]
    [InlineData("Assassin's Creed Syndicate", "assassin’s creed® syndicate")]
    [InlineData("The Witcher 3: Wild Hunt", "Witcher III - Wild Hunt")]
    [InlineData("Grand Theft Auto V", "Grand Theft Auto 5")]
    [InlineData("Assassin's Creed IV: Black Flag", "Assassin's Creed 4 Black Flag")]
    [InlineData("Dungeons & Dragons: Dark Alliance", "Dungeons and Dragons - Dark Alliance")]
    [InlineData("Brütal Legend", "Brutal Legend")]
    [InlineData("Warhammer 40,000: Space Marine 2", "Warhammer 40000 Space Marine II")]
    [InlineData("Split/Second", "Split Second")]
    public void DuplicateKeyMatchesMinorFormattingDifferences(string left, string right)
    {
        Assert.Equal(GamePrioritizer.GetDuplicateKey(left), GamePrioritizer.GetDuplicateKey(right));
    }

    [Theory]
    [InlineData("BioShock", "BioShock 2")]
    [InlineData("BioShock", "BioShock Remastered")]
    [InlineData("Portal", "Portal 2")]
    [InlineData("Mass Effect 2", "Mass Effect 3")]
    [InlineData("Assassin's Creed Syndicate", "Assassin's Creed Syndicate Gold Edition")]
    [InlineData("The Witcher 3: Wild Hunt", "The Witcher 3: Wild Hunt - Complete Edition")]
    [InlineData("Control", "Control Ultimate Edition")]
    [InlineData("Resident Evil 2", "Resident Evil 2 Remake")]
    [InlineData("Resident Evil 2", "Resident Evil 2 (2019)")]
    [InlineData("Resident Evil 4 (2005)", "Resident Evil 4 (2023)")]
    [InlineData("DOOM", "DOOM (2016)")]
    [InlineData("DOOM", "DOOM Eternal")]
    [InlineData("Metro 2033", "Metro 2033 Redux")]
    [InlineData("Cyberpunk 2077", "Cyberpunk 2077: Phantom Liberty")]
    [InlineData("Half-Life 2: Episode One", "Half-Life 2: Episode Two")]
    [InlineData("Final Fantasy VII Remake", "Final Fantasy VII Rebirth")]
    public void DuplicateKeyKeepsSequelsRemakesYearsAndEditionsDistinct(string left, string right)
    {
        Assert.NotEqual(GamePrioritizer.GetDuplicateKey(left), GamePrioritizer.GetDuplicateKey(right));
    }

    [Fact]
    public void EmptyTitlesAreNeverGroupedAsDuplicates()
    {
        var a = Game("", "GOG", "1");
        var b = Game("   ", "Epic", "2");
        var changed = GamePrioritizer.ApplySelectAll([a, b], AppSettings.DefaultLauncherPriority);
        Assert.Empty(changed);
        Assert.True(a.IsSelected);
        Assert.True(b.IsSelected);
    }

    [Fact]
    public void ApplySelectAllIsOrderIndependentAndRespectsConfiguredPriority()
    {
        var epic = Game("Assassin's Creed: Syndicate", "Epic", "epic-acs");
        var ubisoft = Game("Assassin's Creed Syndicate", "Ubisoft", "uplay-acs");
        var single = Game("Hades", "Epic", "epic-hades", selected: false);
        var custom = Game("Hades", "Custom", "custom-hades");

        GamePrioritizer.ApplySelectAll([epic, ubisoft, single, custom], AppSettings.DefaultLauncherPriority);
        Assert.True(ubisoft.IsSelected);
        Assert.False(epic.IsSelected);
        Assert.True(single.IsSelected);
        Assert.False(custom.IsSelected);

        // Reverse input order and swap priority so Epic outranks Ubisoft.
        var customPriority = new[] { "Epic", "GOG", "Ubisoft", "EA", "BattleNet", "Rockstar", "Xbox" };
        GamePrioritizer.ApplySelectAll([custom, single, ubisoft, epic], customPriority);
        Assert.True(epic.IsSelected);
        Assert.False(ubisoft.IsSelected);
        Assert.True(single.IsSelected);
        Assert.False(custom.IsSelected);
    }

    [Fact]
    public void ResolveSelectedDuplicatesDoesNotSelectUncheckedGamesOrClobberSingleManualOverride()
    {
        var gog = Game("Control", "GOG", "gog-1", selected: true);
        var epic = Game("Control", "Epic", "epic-1", selected: true);
        var uncheckedSingle = Game("Portal", "GOG", "gog-2", selected: false);
        var manualUbiOff = Game("Far Cry 6", "Ubisoft", "ubi-1", selected: false);
        var manualEpicOn = Game("Far Cry 6", "Epic", "epic-2", selected: true);

        var changed = GamePrioritizer.ResolveSelectedDuplicates(
            [gog, epic, uncheckedSingle, manualUbiOff, manualEpicOn],
            AppSettings.DefaultLauncherPriority);

        Assert.Same(epic, Assert.Single(changed));
        Assert.True(gog.IsSelected);
        Assert.False(epic.IsSelected);
        Assert.False(uncheckedSingle.IsSelected);
        Assert.False(manualUbiOff.IsSelected);
        Assert.True(manualEpicOn.IsSelected);
    }

    [Fact]
    public void ReconcilePrioritizesNewGamesOrderIndependentlyAndPreservesManualSelections()
    {
        using var db = new SteamSyncDbContext(Path.Combine(_root.FullName, "steamsync.db"));
        var repo = new GameRepository(db);

        // Discover Epic before Ubisoft on a fresh database.
        repo.Reconcile(
            [
                Game("Assassin's Creed: Syndicate", "Epic", "epic-acs"),
                Game("Assassin's Creed Syndicate", "Ubisoft", "ubi-acs"),
                Game("Alan Wake", "Epic", "epic-aw")
            ],
            ["Epic", "Ubisoft"],
            prioritiseLaunchers: true,
            launcherPriority: AppSettings.DefaultLauncherPriority);

        var afterFirst = repo.GetAll();
        Assert.Equal(3, afterFirst.Count);
        Assert.False(afterFirst.Single(g => g.Platform == "Epic" && g.SourceId == "epic-acs").IsSelected);
        Assert.True(afterFirst.Single(g => g.Platform == "Ubisoft").IsSelected);
        Assert.True(afterFirst.Single(g => g.SourceId == "epic-aw").IsSelected);

        // User manually overrides to Epic only.
        var epicAcs = afterFirst.Single(g => g.SourceId == "epic-acs");
        var ubiAcs = afterFirst.Single(g => g.SourceId == "ubi-acs");
        repo.SavePreferences([(epicAcs.Id, true, null), (ubiAcs.Id, false, null)]);

        // Re-scan must preserve manual selection and keep newly discovered duplicate unchecked.
        repo.Reconcile(
            [
                Game("Assassin's Creed: Syndicate", "Epic", "epic-acs"),
                Game("Assassin's Creed Syndicate", "Ubisoft", "ubi-acs"),
                Game("Assassin's Creed Syndicate", "GOG", "gog-acs"),
                Game("Alan Wake", "Epic", "epic-aw")
            ],
            ["Epic", "Ubisoft", "GOG"],
            prioritiseLaunchers: true,
            launcherPriority: AppSettings.DefaultLauncherPriority);

        var afterSecond = repo.GetAll();
        Assert.Equal(4, afterSecond.Count);
        Assert.True(afterSecond.Single(g => g.SourceId == "epic-acs").IsSelected);
        Assert.False(afterSecond.Single(g => g.SourceId == "ubi-acs").IsSelected);
        Assert.False(afterSecond.Single(g => g.SourceId == "gog-acs").IsSelected);
    }

    [Fact]
    public async Task ReconcileDoesNotSuppressNewGameBehindDisabledLauncher()
    {
        using var db = new SteamSyncDbContext(Path.Combine(_root.FullName, "steamsync.db"));
        var repo = new GameRepository(db);

        repo.Reconcile([Game("Control", "GOG", "gog-1")], ["GOG"], prioritiseLaunchers: true);
        repo.Reconcile(
            [Game("Control", "Epic", "epic-1")],
            ["Epic"],
            prioritiseLaunchers: true,
            launcherPriority: AppSettings.DefaultLauncherPriority,
            includeInPriority: g => g.SourcePlatform != "GOG");

        var games = repo.GetAll();
        Assert.True(games.Single(g => g.SourceId == "epic-1").IsSelected);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task SettingsAndGameListViewModelsPersistPriorityAndRespectSelectAll()
    {
        var settingsPath = Path.Combine(_root.FullName, "settings.json");
        var store = new SettingsStore(settingsPath);
        var settingsVm = new SettingsViewModel(store);

        // Move Epic above Ubisoft and persist.
        var epicItem = settingsVm.LauncherPriority.Single(p => p.PlatformId == "Epic");
        settingsVm.MoveLauncherPriority(epicItem, 0);
        Assert.Equal(1, epicItem.Rank);
        settingsVm.SaveSettingsCommand.Execute(null);

        using (var db = new SteamSyncDbContext(Path.Combine(_root.FullName, "steamsync.db")))
        {
            new GameRepository(db).UpsertMany([
                Game("Assassin's Creed Syndicate", "Ubisoft", "ubi-1", selected: false),
                Game("Assassin's Creed: Syndicate", "Epic", "epic-1", selected: false),
                Game("Hades", "GOG", "gog-1", selected: false)
            ]);
        }

        var reloadedStore = new SettingsStore(settingsPath);
        Assert.Equal("Epic", reloadedStore.Current.LauncherPriority[0]);

        var listVm = new GameListViewModel(reloadedStore, _root.FullName, _log);
        await listVm.LoadAsync();

        // Prioritise ON: Select All chooses Epic over Ubisoft and selects Hades.
        Assert.True(listVm.PrioritiseLaunchers);
        listVm.SelectAllCommand.Execute(null);
        Assert.True(listVm.Games.Single(g => g.SourceId == "epic-1").IsSelected);
        Assert.False(listVm.Games.Single(g => g.SourceId == "ubi-1").IsSelected);
        Assert.True(listVm.Games.Single(g => g.SourceId == "gog-1").IsSelected);

        // Prioritise OFF: Select All selects every duplicate.
        listVm.PrioritiseLaunchers = false;
        Assert.False(new SettingsStore(settingsPath).Current.PrioritiseLaunchers);
        listVm.SelectAllCommand.Execute(null);
        Assert.All(listVm.Games, g => Assert.True(g.IsSelected));

        // Toggling Prioritise ON resolves the active duplicate back to Epic (highest configured priority).
        listVm.PrioritiseLaunchers = true;
        Assert.True(listVm.Games.Single(g => g.SourceId == "epic-1").IsSelected);
        Assert.False(listVm.Games.Single(g => g.SourceId == "ubi-1").IsSelected);
        Assert.True(listVm.Games.Single(g => g.SourceId == "gog-1").IsSelected);

        // Manual override remains allowed even when prioritisation is ON.
        listVm.Games.Single(g => g.SourceId == "ubi-1").IsSelected = true;
        await listVm.ShutdownAsync();

        using (var db = new SteamSyncDbContext(Path.Combine(_root.FullName, "steamsync.db")))
        {
            var saved = new GameRepository(db).GetAll();
            Assert.True(saved.Single(g => g.SourceId == "epic-1").IsSelected);
            Assert.True(saved.Single(g => g.SourceId == "ubi-1").IsSelected);
        }
    }

    [Fact]
    public async Task SyncRemovesUncheckedAndDeletedManagedShortcutsAndPreservesUserAndDisabledSources()
    {
        var profileRoot = _root.CreateSubdirectory("steam");
        var vdfDir = profileRoot.CreateSubdirectory("userdata/123/config");
        var vdfPath = Path.Combine(vdfDir.FullName, "shortcuts.vdf");
        var customRoot = _root.CreateSubdirectory("custom").FullName;
        var settings = new AppSettings
        {
            SteamInstallPath = profileRoot.FullName,
            SelectedProfiles = ["123"],
            CustomScanDirectories = [customRoot]
        };

        // Pre-existing user-created shortcut (no SteamSync tag) must never be removed.
        ShortcutsVdfWriter.Write(vdfPath, [new SteamShortcut { AppId = 42, AppName = "Manual Game", Tags = ["Favorite"] }]);

        var ubisoft = Game("Assassin's Creed Syndicate", "Ubisoft", "ubi-1", selected: true);
        var epic = Game("Assassin's Creed: Syndicate", "Epic", "epic-1", selected: true);
        var gog = Game("Hades", "GOG", "gog-1", selected: true);
        var custom = Game("Indie", "Custom", Path.Combine(customRoot, "Indie"), selected: true);
        custom.SourceScope = customRoot;

        var workflow = new LibraryWorkflow(_root.FullName, _log, process: new ClosedSteam());
        using (var db = workflow.OpenDatabase())
            new GameRepository(db).UpsertMany([ubisoft, epic, gog, custom]);

        var first = await workflow.SyncAsync(settings, false, default);
        Assert.Equal(4, first.ShortcutsAdded);
        Assert.Equal(5, ShortcutsVdfParser.Parse(File.ReadAllBytes(vdfPath)).Count);

        // Uncheck Epic, delete GOG from DB, disable Ubisoft and Custom folder.
        using (var db = workflow.OpenDatabase())
        {
            var repo = new GameRepository(db);
            var all = repo.GetAll();
            var epicRow = all.Single(g => g.SourceId == "epic-1");
            repo.SavePreferences([(epicRow.Id, false, null)]);
            repo.Delete(all.Single(g => g.SourceId == "gog-1").Id);
        }
        settings.DetectUbisoft = false;
        settings.CustomScanDirectories = [];

        var second = await workflow.SyncAsync(settings, false, default);
        Assert.Equal(0, second.ShortcutsAdded);
        Assert.Equal(2, second.ShortcutsRemoved);
        var remaining = ShortcutsVdfParser.Parse(File.ReadAllBytes(vdfPath));
        Assert.Equal(3, remaining.Count);
        Assert.Contains(remaining, s => s.AppId == 42);
        Assert.Contains(remaining, s => s.AppName == "Assassin's Creed Syndicate");
        Assert.Contains(remaining, s => s.AppName == "Indie");
        Assert.DoesNotContain(remaining, s => s.AppName == "Assassin's Creed: Syndicate");
        Assert.DoesNotContain(remaining, s => s.AppName == "Hades");

        // Re-checking Epic re-adds it cleanly.
        using (var db = workflow.OpenDatabase())
        {
            var repo = new GameRepository(db);
            var epicRow = repo.GetAll().Single(g => g.SourceId == "epic-1");
            repo.SavePreferences([(epicRow.Id, true, null)]);
        }
        var third = await workflow.SyncAsync(settings, false, default);
        Assert.Equal(1, third.ShortcutsAdded);
        Assert.Equal(0, third.ShortcutsRemoved);
        Assert.Contains(ShortcutsVdfParser.Parse(File.ReadAllBytes(vdfPath)), s => s.AppName == "Assassin's Creed: Syndicate");
    }

    [Fact]
    public void UnlaunchableHigherPriorityEntryDoesNotBeatLaunchableCopy()
    {
        var eaBroken = Game("Need for Speed Carbon", "EA", "Need for Speed Carbon", installed: false, owned: true, selected: true);
        eaBroken.ExePath = null;
        eaBroken.InstallExe = null;
        var customInstalled = Game("Need for Speed Carbon", "Custom", "custom-nfsc", installed: true, owned: true, selected: true);

        var gogInstallable = Game("Control", "GOG", "12345", installed: false, owned: true, selected: false);
        gogInstallable.ExePath = null;
        gogInstallable.InstallExe = @"C:\Windows\explorer.exe";
        var epicInstalled = Game("Control", "Epic", "epic-control", installed: true, owned: true, selected: false);

        GamePrioritizer.ApplySelectAll([eaBroken, customInstalled, gogInstallable, epicInstalled], AppSettings.DefaultLauncherPriority);
        Assert.False(eaBroken.IsSelected);
        Assert.True(customInstalled.IsSelected);
        Assert.True(gogInstallable.IsSelected);
        Assert.False(epicInstalled.IsSelected);

        eaBroken.IsSelected = true;
        var changed = GamePrioritizer.ResolveSelectedDuplicates([eaBroken, customInstalled], AppSettings.DefaultLauncherPriority);
        Assert.Same(eaBroken, Assert.Single(changed));
        Assert.False(eaBroken.IsSelected);
        Assert.True(customInstalled.IsSelected);

        using var db = new SteamSyncDbContext(Path.Combine(_root.FullName, "steamsync.db"));
        var repo = new GameRepository(db);
        var existingEa = Game("Need for Speed Carbon", "EA", "Need for Speed Carbon", installed: false, owned: true, selected: true);
        existingEa.ExePath = null;
        existingEa.InstallExe = null;
        repo.Reconcile([existingEa], ["EA"], prioritiseLaunchers: true, includeUninstalled: true);

        var newCustom = Game("Need for Speed Carbon", "Custom", "custom-nfsc", installed: true, owned: true, selected: true);
        repo.Reconcile([newCustom], ["Custom"], prioritiseLaunchers: true, launcherPriority: AppSettings.DefaultLauncherPriority, includeUninstalled: true);

        Assert.True(repo.GetAll().Single(g => g.SourceId == "custom-nfsc").IsSelected);
    }

    private sealed class ClosedSteam : ISteamProcess
    {
        public bool IsRunning() => false;
        public Task<bool> StopAsync(SyncLogger logger) => throw new InvalidOperationException();
        public bool Launch(SyncLogger logger) => throw new InvalidOperationException();
    }
}
