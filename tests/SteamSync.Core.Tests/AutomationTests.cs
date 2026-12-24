using SteamSync.Core.Data;
using SteamSync.Core.Detection;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;
using SteamSync.UI.ViewModels;

namespace SteamSync.Core.Tests;

public sealed class AutomationTests : IDisposable, ISteamProcess
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSync-Auto-");
    private readonly SyncLogger _log = new(false);
    private readonly BenchmarkFixture _provider = new(1);
    private readonly SettingsStore _settings;
    private readonly LibraryWorkflow _workflow;
    private readonly GameListViewModel _vm;
    private readonly GameDetectionService _service;
    private readonly string _vdf;
    private bool _running;
    public bool IsRunning() => _running;
    public Task<bool> StopAsync(SyncLogger logger) => throw new InvalidOperationException();
    public bool Launch(SyncLogger logger) => throw new InvalidOperationException();

    public AutomationTests()
    {
        var path = _root.FullName;
        _vdf = Path.Combine(_root.CreateSubdirectory("userdata/1/config").FullName, "shortcuts.vdf");
        _settings = new SettingsStore(Path.Combine(path, "preferences.json"));
        _settings.Save(s =>
        {
            s.SteamInstallPath = path;
            s.SelectedProfiles = ["1"];
            s.IncludeUninstalledGames = true;
            s.SteamGridDbApiKey = "fixture";
        });
        _workflow = new LibraryWorkflow(path, _log, _provider, this);
        _vm = new GameListViewModel(_settings, path, _log, _workflow);
        _service = new GameDetectionService(_log) { IncludeUninstalledGames = true };
    }

    [Fact]
    public async Task TrayPauseSurvivesReconfigurationAndResumeRunsOnlyOnce()
    {
        var detector = new Inventory();
        _service.RegisterDetector(detector);
        _settings.Save(s => { s.AutoSyncEnabled = true; s.SelectedProfiles = []; });
        _vm.PauseMonitoring(true);
        _vm.ConfigureAutomation();
        await _vm.RunAutomaticAsync(_service);
        Assert.Equal(0, detector.Calls);
        Assert.Contains("paused", _vm.AutomationStatus);
        _vm.PauseMonitoring(false);
        await _vm.RunAutomaticAsync(_service);
        Assert.Equal(1, detector.Calls);
        await _vm.ShutdownAsync();
        await _vm.RunAutomaticAsync(_service);
        Assert.Equal(1, detector.Calls);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _root.Delete(true);
    }

    private sealed class Inventory : DetectorStatus, IGameDetector
    {
        public string Name => "GOG";
        public string PlatformId => Name;
        public bool Installed, Installing, Missing, Block;
        public string Target = @"C:\Games\original.exe";
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;

        public async Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            Started.TrySetResult();
            if (Block) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Missing) throw new IOException("Incomplete inventory");
            InventoryRead = true;
            return [new DetectedGame { Title = "Fixture 00001", Platform = Name, SourceId = "1",
                IsOwned = true, IsInstalling = Installing, IsInstalled = Installed,
                ExePath = Installed ? Target : null, LaunchArguments = Installed ? "-play" : null }];
        }
    }

    [Fact]
    public async Task OptInDefersUntilSteamClosesAndReconcilesLifecycle()
    {
        var inventory = new Inventory();
        _service.RegisterDetector(inventory);
        await _vm.RunAutomaticAsync(_service);
        Assert.Equal(0, inventory.Calls);
        _settings.Save(s => s.AutoSyncEnabled = true);
        _running = true;
        await _vm.RunAutomaticAsync(_service);
        Assert.Single(_workflow.Load());
        Assert.False(File.Exists(_vdf));
        Assert.Equal(0, _provider.Store + _provider.Grid);
        _running = false;
        async Task<SteamShortcut> Check(string tag)
        {
            await _vm.RunAutomaticAsync(_service);
            Assert.Contains("Last successful", _vm.AutomationStatus);
            var shortcut = Assert.Single(ShortcutsVdfParser.Parse(_vdf));
            Assert.Contains(tag, shortcut.Tags);
            return shortcut;
        }
        var original = await Check("Uninstalled");
        inventory.Installing = true;
        Assert.Equal(original.AppId, (await Check("Installing")).AppId);
        inventory.Installing = false;
        inventory.Installed = true;
        var installed = await Check("Installed");
        Assert.Equal(original.AppId, installed.AppId);
        Assert.Equal("-play", installed.LaunchOptions);
        inventory.Target = @"D:\New\game.exe";
        var moved = await Check("Installed");
        Assert.Contains(inventory.Target, moved.Exe);
        Assert.Contains(@"D:\New", moved.StartDir);
        inventory.Missing = true;
        Assert.Equal(moved.AppId, (await Check("Installed")).AppId);
        Assert.Equal(0, _workflow.GridWrites + _workflow.VariantsGenerated);
        inventory.Missing = false;
        inventory.Installed = false;
        Assert.Equal(original.AppId, (await Check("Uninstalled")).AppId);
        await _vm.ShutdownAsync();
    }

    [Fact]
    public async Task LiveGogArtworkIgnoresDeletedIdReservationButRejectsTwoPresentShortcuts()
    {
        // A previous GOG install left a hidden shortcut, later removed outside SteamSync.
        var old = new DetectedGame
        {
            Title = "Fixture 00001", Platform = "GOG", SourceId = "1", SteamAppId = 0x80000007,
            IsOwned = true, IsSelected = true, ExePath = @"C:\Galaxy\GalaxyClient.exe"
        };
        var injector = new SteamInjectorService(_log, _root.FullName, this);
        Assert.Empty((await injector.SyncAsync([old], ["1"], true)).Errors);
        Assert.Empty((await injector.SyncAsync([old], ["1"], false)).Errors);
        var hidden = Assert.Single(ShortcutsVdfParser.Parse(_vdf));
        Assert.True(hidden.IsHidden);
        ShortcutsVdfWriter.Write(_vdf, []);

        var inventory = new Inventory();
        _service.RegisterDetector(inventory);
        _settings.Save(s => s.AutoSyncEnabled = true);
        await _vm.RunAutomaticAsync(_service);
        var current = Assert.Single(ShortcutsVdfParser.Parse(_vdf));
        Assert.NotEqual(hidden.AppId, current.AppId);
        var journal = File.ReadAllBytes(_vdf + ".steamsync.json");
        var before = File.ReadAllBytes(_vdf);
        var grid = SteamPathResolver.GetGridPath("1", _root.FullName)!;
        var banner = Path.Combine(grid, current.AppId + ".png");
        var gray = File.ReadAllBytes(banner);

        _running = true;
        inventory.Installed = true;
        await _vm.RunAutomaticAsync(_service);
        Assert.True(Assert.Single(_workflow.Load()).IsInstalled);
        Assert.Equal(5, _workflow.GridWrites);
        Assert.NotEqual(gray, File.ReadAllBytes(banner));
        Assert.Equal(BenchmarkFixture.Image, File.ReadAllBytes(banner));
        Assert.False(File.Exists(Path.Combine(grid, hidden.AppId + ".png")));
        Assert.Equal(before, File.ReadAllBytes(_vdf));
        Assert.Equal(journal, File.ReadAllBytes(_vdf + ".steamsync.json"));

        // If both IDs really are present, even a hidden one makes the source ambiguous.
        hidden.OriginalIndex = null; // Reinsert at a fresh VDF index alongside the current entry.
        ShortcutsVdfWriter.Write(_vdf, [current, hidden]);
        inventory.Installed = false;
        await _vm.RunAutomaticAsync(_service);
        Assert.Equal(0, _workflow.GridWrites);
        Assert.Equal(BenchmarkFixture.Image, File.ReadAllBytes(banner));
        await _vm.ShutdownAsync();
    }

    [Fact]
    public async Task RunningSteamReceivesOnlyManagedArtworkUntilExit()
    {
        var inventory = new Inventory();
        _service.RegisterDetector(inventory);
        _settings.Save(s => s.AutoSyncEnabled = true);
        await _vm.RunAutomaticAsync(_service);
        var before = File.ReadAllBytes(_vdf);
        var journal = File.ReadAllBytes(_vdf + ".steamsync.json");
        var id = Assert.Single(ShortcutsVdfParser.Parse(before)).AppId;
        var grid = SteamPathResolver.GetGridPath("1", _root.FullName)!;
        var poster = Path.Combine(grid, id + "p.png");
        File.WriteAllText(poster, "custom");
        _running = true;
        inventory.Installed = true;
        await _vm.RunAutomaticAsync(_service);
        Assert.Contains("pending", _vm.StatusMessage);
        Assert.Equal(4, _workflow.GridWrites);
        Assert.Equal("custom", File.ReadAllText(poster));
        Assert.Equal(before, File.ReadAllBytes(_vdf));
        Assert.Equal(journal, File.ReadAllBytes(_vdf + ".steamsync.json"));
        Assert.False(File.Exists(_vdf + ".steamsync.pending"));
        await _vm.RunAutomaticAsync(_service);
        Assert.Equal(0, _workflow.GridWrites);
        _running = false;
        await _vm.RunAutomaticAsync(_service);
        Assert.Contains("Installed", Assert.Single(ShortcutsVdfParser.Parse(_vdf)).Tags);
        Assert.Equal(0, _workflow.GridWrites);
        await _vm.ShutdownAsync();
    }

    [Fact]
    public async Task MissingInventoryCannotRemoveAnOmittedManagedShortcut()
    {
        var inventory = new Inventory { Installed = true };
        _service.RegisterDetector(inventory);
        _settings.Save(s => s.AutoSyncEnabled = true);
        await _vm.RunAutomaticAsync(_service);
        var original = Assert.Single(ShortcutsVdfParser.Parse(_vdf));
        _vm.ClearDatabaseCommand.Execute(null);
        await _vm.ConfirmClearCommand.ExecuteAsync(null);
        inventory.Missing = true;
        await _vm.RunAutomaticAsync(_service);
        Assert.Empty(_workflow.Load());
        Assert.Equal(original.AppId, Assert.Single(ShortcutsVdfParser.Parse(_vdf)).AppId);
        await _vm.ShutdownAsync();
    }

    [Fact]
    public async Task ConcurrentOperationsSkipAndShutdownCancelsDiscoveryAndTimer()
    {
        var inventory = new Inventory { Block = true };
        _service.RegisterDetector(inventory);
        _settings.Save(s => s.AutoSyncEnabled = true);
        _vm.ConfigureAutomation();
        var pending = _vm.RunAutomaticAsync(_service);
        await inventory.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _vm.RunAutomaticAsync(_service);
        await _vm.SyncToSteamCommand.ExecuteAsync(null);
        Assert.Equal(1, inventory.Calls);
        await _vm.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await pending;
        Assert.False(_vm.IsBusy);
        Assert.Contains("Cancelled", _vm.StatusMessage);
        Assert.False(File.Exists(_vdf));
    }

    [Fact]
    public async Task CustomFolderPicksUpNewFilesWithoutManualDetection()
    {
        var root = _root.CreateSubdirectory("games");
        _settings.Save(s =>
        {
            s.AutoSyncEnabled = false;
            s.DetectEpic = s.DetectGog = s.DetectUbisoft = s.DetectEa = false;
            s.DetectBattleNet = s.DetectRockstar = s.DetectXbox = false;
            s.CustomScanDirectories = [root.FullName];
            s.SelectedProfiles = [];
        });
        var settings = new SettingsViewModel(_settings);
        settings.Saved += _vm.ConfigureAutomation;
        Assert.Empty(_vm.Games);
        var folder = root.CreateSubdirectory("Example Quest");
        using (var file = File.Create(Path.Combine(folder.FullName, "ExampleQuest.exe")))
            file.SetLength(10 * 1024 * 1024);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(_vm.IsBusy) && !_vm.IsBusy) finished.TrySetResult();
        };
        settings.AutoSyncEnabled = true;
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(Assert.Single(_vm.Games).IsInstalled);
        Assert.False(File.Exists(_vdf));
        await _vm.ShutdownAsync();
    }
}
