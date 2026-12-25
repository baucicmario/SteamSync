using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;

namespace SteamSync.Core.Tests;

public sealed class SteamProfileTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSyncProfile-");
    private readonly FakeClient _client = new();
    private readonly SteamInjectorService _injector;

    public SteamProfileTests()
    {
        foreach (var id in new[] { "1", "2" }) Directory.CreateDirectory(Path.GetDirectoryName(Vdf(id))!);
        _injector = new SteamInjectorService(new SyncLogger(false), _root.FullName, _client);
    }

    private string Vdf(string id = "1") => Path.Combine(_root.FullName, "userdata", id, "config", "shortcuts.vdf");
    private static DetectedGame Game(uint id = 100) => new()
    {
        SteamAppId = id, Title = "Drive", SourceId = "drive-" + id, Platform = "Example",
        ExePath = @"C:\Games\drive.exe", IsOwned = true, IsInstalled = true, IsSelected = true
    };
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void ProcessIdentityResolvesAlternatePathsAndRejectsUnreadableCandidates()
    {
        var image = Path.Combine(_root.FullName, "éxample.exe");
        File.WriteAllText(image, "synthetic");
        var alternate = Path.Combine(_root.FullName, "userdata", "..", "éxample.exe");
        Assert.True(SteamProcessManager.MatchesTarget(() => false, () => alternate, image));
        var other = Path.Combine(_root.FullName, "userdata", "éxample.exe");
        File.WriteAllText(other, "different");
        Assert.False(SteamProcessManager.MatchesTarget(() => false, () => other, image));
        Assert.Throws<FileNotFoundException>(() =>
            SteamProcessManager.MatchesTarget(() => false, () => image + ".missing", image));
        var denied = new System.ComponentModel.Win32Exception(5);
        Assert.Same(denied, Assert.Throws<System.ComponentModel.Win32Exception>(() =>
            SteamProcessManager.MatchesTarget(() => throw denied, () => image, image)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeniedInspectionFailsClosedBeforeWriting(bool force)
    {
        _client.OnCheck = () => throw new System.ComponentModel.Win32Exception(5);
        var result = force ? await _injector.ForceSyncAsync([Game()], ["1"], true)
            : await _injector.SyncAsync([Game()], ["1"], true);
        Assert.Contains("Close Steam manually", Assert.Single(result.Errors));
        Assert.Equal(0, _client.Launches);
        Assert.False(File.Exists(Vdf()));
        Assert.False(File.Exists(Vdf() + ".steamsync.pending"));
    }

    [Fact]
    public async Task FailedShutdownAndRestartCheckKeepOriginalErrorFirst()
    {
        _client.Running = true;
        _client.AfterStop = () =>
        {
            _client.OnCheck = () => throw new InvalidOperationException("secondary failure");
            throw new InvalidOperationException("primary failure");
        };
        var result = await _injector.ForceSyncAsync([Game()], ["1"], true);
        Assert.Collection(result.Errors, first => Assert.Contains("primary failure", first),
            second => Assert.Contains("secondary failure", second));
        Assert.False(File.Exists(Vdf()));
        Assert.Equal(0, _client.Launches);
    }

    [Fact]
    public void ShutdownRaceIgnoresOnlyConfirmedExits()
    {
        var partial = new System.ComponentModel.Win32Exception(299);
        bool exited = false;
        Assert.False(SteamProcessManager.MatchesTarget(() => exited, () =>
        {
            exited = true;
            throw partial;
        }, "steam.exe"));
        int attempts = 0;
        Assert.True(SteamProcessManager.MatchesTarget(() => false,
            () => ++attempts == 1 ? throw partial : "STEAM.exe", "steam.exe"));
        Assert.False(SteamProcessManager.MatchesTarget(() => false, () => "other/steam.exe", "steam.exe"));
        Assert.Throws<System.ComponentModel.Win32Exception>(() =>
            SteamProcessManager.MatchesTarget(() => false, () => throw partial, "steam.exe"));
        Assert.Throws<System.ComponentModel.Win32Exception>(() =>
            SteamProcessManager.MatchesTarget(() => false, () => throw new System.ComponentModel.Win32Exception(5), "steam.exe"));
    }

    [Fact]
    public async Task UnverifiedExactIdAndOrphanCannotBeAdoptedOrHidden()
    {
        var game = Game();
        game.ManualTitle = game.ManualLaunch = true;
        var initial = ShortcutsVdfWriter.Serialize([new SteamShortcut
        {
            AppId = 100, AppName = "Other", Exe = "other.exe", Tags = ["SteamSync", "Uninstalled"]
        }, new SteamShortcut { AppId = 200, AppName = "Drive", Tags = ["SteamSync", "Installing"] }]);
        File.WriteAllBytes(Vdf(), initial);
        var result = await _injector.SyncAsync([game], ["1"], false);
        Assert.Empty(result.ProfileAppIds["1"]);
        Assert.NotEmpty(result.Messages.Concat(result.Errors));
        Assert.Equal(initial, File.ReadAllBytes(Vdf()));
        Assert.False(File.Exists(Vdf() + ".steamsync.json"));
    }

    [Fact]
    public async Task HiddenShortcutNeedsValidActionAndDeletedIdStaysReserved()
    {
        var game = Game();
        game.IsInstalled = false;
        await _injector.SyncAsync([game], ["1"], true);
        await _injector.SyncAsync([game], ["1"], false);
        game.ExePath = "";
        var skipped = await _injector.SyncAsync([game], ["1"], true);
        Assert.Equal(0, skipped.FilesWritten);
        Assert.True(Assert.Single(ShortcutsVdfParser.Parse(Vdf())).IsHidden);
        ShortcutsVdfWriter.Write(Vdf(), []);
        var other = Game();
        other.SourceId = "other";
        Assert.Single((await _injector.SyncAsync([other], ["1"], true)).Errors);
        Assert.Empty(ShortcutsVdfParser.Parse(Vdf()));
    }

    [Fact]
    public async Task OnlyGeneratedVrTagsAreRemovedAndFirstAdoptionPreservesSteamTitle()
    {
        var first = Game();
        var second = Game(101);
        second.ExePath = @"C:\Games\other.exe";
        second.ManualTitle = true;
        ShortcutsVdfWriter.Write(Vdf(), [new SteamShortcut
        {
            AppId = 101, AppName = "Steam title", Exe = second.ExePath, OpenVr = 1,
            Tags = ["SteamSync", "Installed", "VR"]
        }]);
        first.StartDir = "";
        first.IsVR = second.IsVR = true;
        Assert.Empty((await _injector.SyncAsync([first, second], ["1"], true)).Errors);
        first.IsVR = second.IsVR = false;
        Assert.Empty((await _injector.SyncAsync([first, second], ["1"], true)).Errors);
        var entries = ShortcutsVdfParser.Parse(Vdf()).ToDictionary(s => s.AppId);
        Assert.DoesNotContain("VR", entries[100].Tags);
        Assert.Equal(@"C:\Games", entries[100].StartDir.Trim('"'));
        Assert.Contains("VR", entries[101].Tags);
        Assert.Equal("Steam title", entries[101].AppName);
    }

    [Fact]
    public async Task IncrementalMerge_PreservesMetadataAndSkipsUnchangedProfile()
    {
        var game = Game();
        var user = new SteamShortcut { AppId = 50, AppName = "User", Tags = ["Favorite"] };
        var legacy = new SteamShortcut
        {
            AppId = 100, AppName = "My title", Icon = @"C:\Mine.ico", IsHidden = true,
            AllowDesktopConfig = false, AllowOverlay = false, LastPlayTime = 31, OpenVr = 1,
            Exe = "\"custom.exe\"", LaunchOptions = "-mine", Tags = ["SteamSync", "Installed", "Favorites", "VR"]
        };
        var initial = ShortcutsVdfWriter.Serialize([user, legacy]);
        File.WriteAllBytes(Vdf(), initial);

        var result = await _injector.SyncAsync([game, Game(101)], ["1"], true);
        Assert.Empty(result.Errors);
        Assert.Equal(1, result.FilesWritten);
        Assert.Equal(initial, File.ReadAllBytes(Vdf() + ".bak"));
        Assert.False(File.Exists(Vdf("2")));
        var output = File.ReadAllBytes(Vdf());
        Assert.True(output.AsSpan().StartsWith(initial.AsSpan(0, initial.Length - 2)));
        var unchanged = await _injector.SyncAsync([game, Game(101)], ["1"], true);
        Assert.Empty(unchanged.Errors);
        Assert.Equal(0, unchanged.FilesWritten);
        Assert.Equal(output, File.ReadAllBytes(Vdf()));
        Assert.Equal(3, ShortcutsVdfParser.Parse(Vdf()).Count);
        var removed = await _injector.SyncAsync([game], ["1"], true);
        Assert.Empty(removed.Errors);
        Assert.Equal(1, removed.FilesWritten);
        Assert.Equal(1, removed.ShortcutsRemoved);
        Assert.Equal([50u, 100u], ShortcutsVdfParser.Parse(Vdf()).Select(s => s.AppId).ToArray());
    }

    [Fact]
    public async Task SelectionVisibilityAndReinstall_PreserveIdentityAndManualHide()
    {
        var first = Game();
        var second = Game(101);
        var excluded = Game(102);
        first.IsInstalled = second.IsInstalled = excluded.IsInstalled = false;
        excluded.IsSelected = false;
        var games = new[] { first, second, excluded };
        var result = await _injector.SyncAsync(games, ["1", "2"], true);
        Assert.Empty(result.Errors);
        Assert.Equal(2, result.FilesWritten);
        var before = ShortcutsVdfParser.Parse(Vdf());
        Assert.Equal(2, before.Count);
        before[1].IsHidden = true;
        ShortcutsVdfWriter.Write(Vdf(), before);
        var other = File.ReadAllBytes(Vdf("2"));
        result = await _injector.SyncAsync(games, ["1"], false);
        Assert.Empty(result.Errors);
        Assert.All(ShortcutsVdfParser.Parse(Vdf()), s => Assert.True(s.IsHidden));
        Assert.Equal(other, File.ReadAllBytes(Vdf("2")));
        Assert.Equal(0, (await _injector.SyncAsync(games, ["1"], false)).FilesWritten);

        var afterRestart = new SteamInjectorService(new SyncLogger(false), _root.FullName, _client);
        result = await afterRestart.SyncAsync(games, ["1"], true);
        Assert.Empty(result.Errors);
        Assert.False(ShortcutsVdfParser.Parse(Vdf())[0].IsHidden);
        Assert.True(ShortcutsVdfParser.Parse(Vdf())[1].IsHidden);
        await afterRestart.SyncAsync(games, ["1"], false);
        first.IsInstalled = true;
        first.ExePath = @"D:\Games\Play.exe";
        result = await afterRestart.SyncAsync(games, ["1"], false);
        Assert.Empty(result.Errors);
        var entries = ShortcutsVdfParser.Parse(Vdf());
        Assert.Equal(2, entries.Count);
        Assert.False(entries[0].IsHidden);
        Assert.Equal(first.SteamAppId, entries[0].AppId);
        Assert.Contains("Play.exe", entries[0].Exe);
        Assert.Contains("Installed", entries[0].Tags);
        Assert.True(entries[1].IsHidden);
    }

    [Fact]
    public async Task SteamPlayOverrideReturnsAfterInstallAndSurvivesAnotherSync()
    {
        var game = Game();
        await _injector.SyncAsync([game], ["1"], true);
        var entries = ShortcutsVdfParser.Parse(Vdf());
        entries[0].LaunchOptions = "-my-settings";
        ShortcutsVdfWriter.Write(Vdf(), entries);
        game.IsInstalled = false;
        game.ExePath = "explorer.exe";
        game.LaunchArguments = "uplay://install/987";
        await _injector.SyncAsync([game], ["1"], true);
        Assert.Equal(game.LaunchArguments, Assert.Single(ShortcutsVdfParser.Parse(Vdf())).LaunchOptions);
        await _injector.SyncAsync([Game()], ["1"], true);
        Assert.Equal(0, (await _injector.SyncAsync([Game()], ["1"], true)).FilesWritten);
        Assert.Equal("-my-settings", Assert.Single(ShortcutsVdfParser.Parse(Vdf())).LaunchOptions);
    }

    [Fact]
    public async Task CorruptOrLockedInput_IsNeverOverwrittenAndDoesNotBlockOtherProfiles()
    {
        byte[] truncated = [0, 115, 0];
        File.WriteAllBytes(Vdf(), truncated);
        var result = await _injector.SyncAsync([Game()], ["1", "2"], false);
        Assert.Single(result.Errors);
        Assert.Equal("2", Assert.Single(result.SuccessfulProfiles));
        Assert.Equal(truncated, File.ReadAllBytes(Vdf()));
        Assert.False(File.Exists(Vdf() + ".bak"));

        var original = File.ReadAllBytes(Vdf("2"));
        using (File.Open(Vdf("2"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var locked = await _injector.SyncAsync([Game(101)], ["2"], true);
            Assert.Single(locked.Errors);
            Assert.Equal(0, locked.FilesWritten);
            Assert.Equal(original, File.ReadAllBytes(Vdf("2")));
        }
        var retry = await _injector.SyncAsync([Game(), Game(101)], ["2"], true);
        Assert.Empty(retry.Errors);
        Assert.Equal(original, File.ReadAllBytes(Vdf("2") + ".bak"));
        Assert.Equal(2, ShortcutsVdfParser.Parse(Vdf("2")).Count);
    }

    [Fact]
    public async Task CollidingOrAmbiguousIds_NeverAdoptUserShortcutsOrAssignArtwork()
    {
        var before = ShortcutsVdfWriter.Serialize([new SteamShortcut { AppId = 100, AppName = "Mine" }]);
        File.WriteAllBytes(Vdf(), before);
        var result = await _injector.SyncAsync([Game(), Game(101), Game(101)], ["1"], true);
        Assert.Equal(2, result.Errors.Count);
        Assert.Empty(result.SyncedAppIds["1"]);
        Assert.Equal(before, File.ReadAllBytes(Vdf()));

        var game = Game(201);
        await _injector.SyncAsync([game], ["2"], true);
        game.SourceId = "unrelated";
        result = await _injector.SyncAsync([game], ["2"], true);
        Assert.Single(result.Errors);
        Assert.Equal(0, result.FilesWritten);
    }

    [Fact]
    public async Task LegacyInstallAction_RequiresProductEvidenceAndKeepsProfileSpecificIdAfterRename()
    {
        var legacy = new SteamShortcut
        {
            AppId = 555, AppName = "Drive", Exe = "\"Uplay.exe\"",
            LaunchOptions = "\"uplay://install/987\"", Tags = ["SteamSync", "Uninstalled", "My list"]
        };
        ShortcutsVdfWriter.Write(Vdf(), [legacy]);
        var game = Game();
        game.Platform = "Ubisoft";
        game.SourceId = "98";
        var ambiguous = await _injector.SyncAsync([game], ["1"], true);
        Assert.Single(ambiguous.Errors);
        Assert.Empty(ambiguous.SyncedAppIds["1"]);
        Assert.Equal(0, ambiguous.FilesWritten);

        game.SourceId = "987";
        var adopted = await _injector.SyncAsync([game], ["1", "2"], true);
        Assert.Empty(adopted.Errors);
        Assert.Equal(555u, adopted.ProfileAppIds["1"][100]);
        Assert.Equal(100u, adopted.ProfileAppIds["2"][100]);
        var current = Assert.Single(ShortcutsVdfParser.Parse(Vdf()));
        Assert.Contains("My list", current.Tags);
        Assert.Contains("Installed", current.Tags);
        Assert.Contains("drive.exe", current.Exe);
        game.Title = "Drive Reloaded";
        var renamed = await _injector.SyncAsync([game], ["1", "2"], true);
        Assert.Empty(renamed.Errors);
        Assert.Equal(555u, Assert.Single(ShortcutsVdfParser.Parse(Vdf())).AppId);
        Assert.Equal(0, (await _injector.SyncAsync([game], ["1", "2"], true)).FilesWritten);
    }

    [Fact]
    public async Task LegacyInstalledUbisoftAndGogShortcuts_AreAdoptedByProductId()
    {
        ShortcutsVdfWriter.Write(Vdf(), [
            new SteamShortcut
            {
                AppId = 3420660540, AppName = "Assassin's Creed Odyssey",
                Exe = "\"D:/Games/Odyssey/ACOdyssey_plus.exe\"", LaunchOptions = "uplay://launch/5059/0",
                Tags = ["SteamSync", "Installed"]
            },
            new SteamShortcut
            {
                AppId = 4107641258, AppName = "Cyberpunk 2077",
                Exe = "\"E:\\Games\\Cyberpunk 2077\\REDprelauncher.exe\"", LaunchOptions = "1423049311",
                Tags = ["SteamSync", "Installed"]
            }
        ]);

        var odyssey = new DetectedGame
        {
            SteamAppId = 3520207266, Title = "Assassin's Creed Odyssey", Platform = "Ubisoft", SourceId = "5059",
            IsOwned = true, IsInstalled = true, IsSelected = true, ExePath = @"C:\WINDOWS\explorer.exe",
            LaunchArguments = "\"uplay://launch/5059/0\"", InstallArguments = "\"uplay://install/5059\""
        };
        var cyberpunk = new DetectedGame
        {
            SteamAppId = 2917618937, Title = "Cyberpunk 2077", Platform = "GOG", SourceId = "1423049311",
            IsOwned = true, IsInstalled = true, IsSelected = true, ExePath = @"E:\Games\Cyberpunk 2077\REDprelauncher.exe",
            LaunchArguments = "", InstallArguments = "\"goggalaxy://openGameView/1423049311\""
        };

        var result = await _injector.SyncAsync([odyssey, cyberpunk], ["1"], false);
        Assert.Empty(result.Errors);
        Assert.Equal(3420660540u, result.ProfileAppIds["1"][3520207266]);
        Assert.Equal(4107641258u, result.ProfileAppIds["1"][2917618937]);
        var entries = ShortcutsVdfParser.Parse(Vdf());
        Assert.Equal(2, entries.Count);
        Assert.Equal(odyssey.LaunchArguments, entries[0].LaunchOptions);
        Assert.Contains("explorer.exe", entries[0].Exe);
        Assert.Empty(entries[1].LaunchOptions);
        Assert.Equal(0, (await _injector.SyncAsync([odyssey, cyberpunk], ["1"], false)).FilesWritten);
    }

    [Fact]
    public async Task EditBeforeCommitLeavesNewFileAndAllowsRetry()
    {
        var game = Game();
        await _injector.SyncAsync([game], ["1"], true);
        var external = ShortcutsVdfParser.Parse(Vdf());
        external[0].AppName = "Steam edit";
        var bytes = ShortcutsVdfWriter.Serialize(external);
        game.IsVR = true;
        _client.OnCheck = () => File.WriteAllBytes(Vdf(), bytes);
        Assert.Throws<ShortcutsVdfWriter.BeforeCommitException>(() =>
            new ShortcutProfile(Vdf()).Sync([game], true, _client, default));
        Assert.Equal(bytes, File.ReadAllBytes(Vdf()));
        Assert.False(File.Exists(Vdf() + ".steamsync.pending"));
        _client.OnCheck = null;
        Assert.Empty((await _injector.SyncAsync([game], ["1"], true)).Errors);
        Assert.Equal("Steam edit", Assert.Single(ShortcutsVdfParser.Parse(Vdf())).AppName);
    }

    [Fact]
    public async Task InterruptedBackupRotationRecoversWithoutRewritingCommittedFile()
    {
        var game = Game();
        await _injector.SyncAsync([game], ["1"], true);
        var original = File.ReadAllBytes(Vdf());
        var profile = new ShortcutProfile(Vdf(), (temp, path, backup) =>
        {
            File.Replace(temp, path, backup);
            throw new IOException("Simulated interruption after replacement");
        });
        game.IsVR = true;
        Assert.Throws<IOException>(() => profile.Sync([game], true, _client, default));
        Assert.True(File.Exists(Vdf() + ".steamsync.pending"));
        Assert.True(File.Exists(Vdf() + ".steamsync.displaced"));
        var retry = await _injector.SyncAsync([game], ["1"], true);
        Assert.Empty(retry.Errors);
        Assert.Equal(0, retry.FilesWritten);
        Assert.False(File.Exists(Vdf() + ".steamsync.pending"));
        Assert.False(File.Exists(Vdf() + ".steamsync.displaced"));
        Assert.Equal(original, File.ReadAllBytes(Vdf() + ".bak"));
        Assert.Contains("VR", Assert.Single(ShortcutsVdfParser.Parse(Vdf())).Tags);
    }

    [Fact]
    public async Task RaceAtReplacePreservesActualDisplacedFileAcrossRecovery()
    {
        var game = Game();
        await _injector.SyncAsync([game], ["1"], true);
        var external = ShortcutsVdfParser.Parse(Vdf());
        external[0].AppName = "Racing edit";
        var bytes = ShortcutsVdfWriter.Serialize(external);
        var profile = new ShortcutProfile(Vdf(), (temp, path, backup) =>
        {
            File.WriteAllBytes(path + ".other", bytes);
            File.Replace(path + ".other", path, null);
            File.Replace(temp, path, backup);
        });
        game.IsVR = true;
        Assert.Throws<IOException>(() => profile.Sync([game], true, _client, default));
        Assert.True(File.Exists(Vdf() + ".steamsync.pending"));
        var retry = await _injector.SyncAsync([game], ["1"], true);
        Assert.Single(retry.Errors);
        Assert.Empty(retry.ProfileAppIds);
        Assert.Equal(bytes, File.ReadAllBytes(Vdf() + ".steamsync.displaced"));
        Assert.True(File.Exists(Vdf() + ".steamsync.pending"));
    }

    [Fact]
    public async Task PendingJournalRecoversCommittedBytesAndRejectsAnUnrelatedEdit()
    {
        await _injector.SyncAsync([Game()], ["1"], true);
        var journal = Vdf() + ".steamsync.json";
        var pending = Vdf() + ".steamsync.pending";
        File.Move(journal, pending);
        var recovered = await _injector.SyncAsync([Game()], ["1"], true);
        Assert.Empty(recovered.Errors);
        Assert.Equal(0, recovered.FilesWritten);
        Assert.True(File.Exists(journal));
        Assert.False(File.Exists(pending));

        File.Move(journal, pending);
        var modified = ShortcutsVdfParser.Parse(Vdf());
        modified[0].AppName = "Other writer";
        ShortcutsVdfWriter.Write(Vdf(), modified);
        var conflict = await _injector.SyncAsync([Game()], ["1"], true);
        Assert.Single(conflict.Errors);
        Assert.Equal(0, conflict.FilesWritten);
        Assert.True(File.Exists(pending));
        Assert.Equal("Other writer", Assert.Single(ShortcutsVdfParser.Parse(Vdf())).AppName);
    }

    [Fact]
    public async Task ManualEditInSteam_IsRetainedWhenAnotherFieldChanges()
    {
        var game = Game();
        game.ManualLaunch = game.ManualTitle = true;
        game.ManualVR = false;
        await _injector.SyncAsync([game], ["1"], true);
        var shortcuts = ShortcutsVdfParser.Parse(Vdf());
        shortcuts[0].AppName = "Edited in Steam";
        shortcuts[0].LaunchOptions = "-custom";
        shortcuts[0].OpenVr = 1;
        ShortcutsVdfWriter.Write(Vdf(), shortcuts);
        var next = await _injector.SyncAsync([game, Game(101)], ["1"], true);
        Assert.Empty(next.Errors);
        var saved = ShortcutsVdfParser.Parse(Vdf())[0];
        Assert.Equal("Edited in Steam", saved.AppName);
        Assert.Equal("-custom", saved.LaunchOptions);
        Assert.Equal(1u, saved.OpenVr);
    }

    [Fact]
    public async Task ForceSync_RestartsRunningClientEvenOnCancellation()
    {
        using var cts = new CancellationTokenSource();
        _client.Running = true;
        _client.AfterStop = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _injector.ForceSyncAsync([Game()], ["1"], true, cts.Token));
        Assert.True(_client.Running);
        Assert.Equal(1, _client.Launches);
        Assert.False(File.Exists(Vdf()));
    }

    [Fact]
    public async Task ForceSync_RespectsInitialStateAndKeepsClientClosedUntilArtworkFinishes()
    {
        _client.Running = true;
        var blocked = await _injector.SyncAsync([Game()], ["1"], true);
        Assert.Single(blocked.Errors);
        Assert.False(File.Exists(Vdf()));
        var active = await _injector.ForceSyncAsync([Game()], ["1"], true, beforeRestart: (result, _) =>
        {
            Assert.False(_client.Running);
            Assert.Single(result.SyncedAppIds["1"]);
            return Task.CompletedTask;
        });
        Assert.Empty(active.Errors);
        Assert.True(_client.Running);
        Assert.Equal(0, (await _injector.SyncAsync([Game()], ["1"], true)).FilesWritten);
        _client.Running = false;
        var inactive = await _injector.ForceSyncAsync([Game()], ["1"], true);
        Assert.Empty(inactive.Errors);
        Assert.False(_client.Running);
        Assert.Equal(1, _client.Launches);
    }

    [Fact]
    public async Task InvalidProfile_RejectsTraversalAndDoesNotStopClient()
    {
        _client.Running = true;
        var result = await _injector.ForceSyncAsync([Game()], ["../1", "999"], true);
        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(0, _client.Launches);
        Assert.True(_client.Running);
        Assert.Null(SteamPathResolver.GetGridPath("../1", _root.FullName));
        var grid = SteamPathResolver.GetGridPath("1", _root.FullName);
        Assert.NotNull(grid);
        Assert.False(Directory.Exists(grid));
    }

    [Fact]
    public async Task SortUninstalledLast_ManagesSortAsWithoutChangingDisplayTitleOrManualEdits()
    {
        var installed = Game(100);
        installed.Title = "Zelda";
        var uninstalledA = Game(101);
        uninstalledA.Title = "Alpha";
        uninstalledA.IsInstalled = false;
        var installingB = Game(102);
        installingB.Title = "Beta";
        installingB.IsInstalled = false;
        installingB.IsInstalling = true;
        var games = new[] { installed, uninstalledA, installingB };

        // Initial closed sync with sort enabled
        var first = await _injector.SyncAsync(games, ["1"], true, sortUninstalledLast: true);
        Assert.Empty(first.Errors);
        Assert.Equal(1, first.FilesWritten);
        var entries = ShortcutsVdfParser.Parse(Vdf()).ToDictionary(s => s.AppId);
        Assert.Equal("Zelda", entries[100].AppName);
        Assert.Equal("", entries[100].SortAs);
        Assert.DoesNotContain("sortas", System.Text.Encoding.UTF8.GetString(ShortcutsVdfWriter.Serialize([entries[100]])), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Alpha", entries[101].AppName);
        Assert.Equal("zzzzzzzzz Alpha", entries[101].SortAs);
        Assert.Equal("Beta", entries[102].AppName);
        Assert.Equal("zzzzzzzzz Beta", entries[102].SortAs);
        // Verify sort order: installed first, uninstalled alphabetical underneath
        var ordered = entries.Values.OrderBy(s => string.IsNullOrEmpty(s.SortAs) ? s.AppName : s.SortAs, StringComparer.OrdinalIgnoreCase)
            .Select(s => s.AppName).ToArray();
        Assert.Equal(["Zelda", "Alpha", "Beta"], ordered);

        // Warm sync is a no-op
        Assert.Equal(0, (await _injector.SyncAsync(games, ["1"], true, sortUninstalledLast: true)).FilesWritten);

        // Rename updates owned sortas; manual Steam edit protects Beta from overwrite/clear
        uninstalledA.Title = "Alpha Remastered";
        var edited = ShortcutsVdfParser.Parse(Vdf());
        edited.Single(s => s.AppId == 102).SortAs = "01 - My Beta";
        ShortcutsVdfWriter.Write(Vdf(), edited);
        var second = await _injector.SyncAsync(games, ["1"], true, sortUninstalledLast: true);
        Assert.Empty(second.Errors);
        entries = ShortcutsVdfParser.Parse(Vdf()).ToDictionary(s => s.AppId);
        Assert.Equal("zzzzzzzzz Alpha Remastered", entries[101].SortAs);
        Assert.Equal("01 - My Beta", entries[102].SortAs);

        // If Steam strips sortas from VDF, next sync re-applies it
        edited = ShortcutsVdfParser.Parse(Vdf());
        edited.Single(s => s.AppId == 101).SortAs = "";
        ShortcutsVdfWriter.Write(Vdf(), edited);
        await _injector.SyncAsync(games, ["1"], true, sortUninstalledLast: true);
        Assert.Equal("zzzzzzzzz Alpha Remastered", ShortcutsVdfParser.Parse(Vdf()).Single(s => s.AppId == 101).SortAs);

        // Installing clears owned sortas; manual sortas stays untouched
        uninstalledA.IsInstalled = true;
        installingB.IsInstalled = true;
        installingB.IsInstalling = false;
        await _injector.SyncAsync(games, ["1"], true, sortUninstalledLast: true);
        entries = ShortcutsVdfParser.Parse(Vdf()).ToDictionary(s => s.AppId);
        Assert.Equal("", entries[101].SortAs);
        Assert.Equal("01 - My Beta", entries[102].SortAs);

        // Toggle off clears owned sortas on uninstalled shortcuts without touching manual ones
        uninstalledA.IsInstalled = false;
        await _injector.SyncAsync(games, ["1"], true, sortUninstalledLast: true);
        Assert.Equal("zzzzzzzzz Alpha Remastered", ShortcutsVdfParser.Parse(Vdf()).Single(s => s.AppId == 101).SortAs);
        await _injector.SyncAsync(games, ["1"], true, sortUninstalledLast: false);
        entries = ShortcutsVdfParser.Parse(Vdf()).ToDictionary(s => s.AppId);
        Assert.Equal("", entries[101].SortAs);
        Assert.Equal("01 - My Beta", entries[102].SortAs);
        Assert.Equal(0, (await _injector.SyncAsync(games, ["1"], true, sortUninstalledLast: false)).FilesWritten);
    }

    private sealed class FakeClient : ISteamProcess
    {
        public int Launches;
        public bool Running;
        public Action? AfterStop;
        public Action? OnCheck;
        public bool IsRunning() { OnCheck?.Invoke(); return Running; }
        public Task<bool> StopAsync(SyncLogger logger)
        {
            Running = false;
            AfterStop?.Invoke();
            return Task.FromResult(true);
        }
        public bool Launch(SyncLogger logger)
        {
            Launches++;
            return Running = true;
        }
    }
}
