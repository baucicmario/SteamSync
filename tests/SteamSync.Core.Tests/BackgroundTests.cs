using SteamSync.Core.Detection;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.UI;

namespace SteamSync.Core.Tests;

public class BackgroundTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task IdleMonitoringDoesNotRequestScans()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-Idle-");
        try
        {
            var settings = new AppSettings
            {
                DetectEpic = false, DetectGog = false, DetectUbisoft = false,
                CustomScanDirectories = [root.FullName]
            };
            await using var log = new SyncLogger(false);
            int calls = 0;
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            async Task Measure(string label)
            {
                var start = process.TotalProcessorTime;
                await Task.Delay(TimeSpan.FromSeconds(10));
                output.WriteLine($"{label} CPU ms over 10s: {(process.TotalProcessorTime - start).TotalMilliseconds:F2}");
            }
            bool benchmark = Environment.GetEnvironmentVariable("STEAMSYNC_WATCH_BENCH") == "1";
            string path = Path.Combine(root.FullName, "active.log");
            File.WriteAllText(path, "initial");
            if (benchmark)
            {
                await Task.Delay(5000);
                await Measure("Baseline");
            }
            using var monitor = new InventoryMonitor(settings, log, _ => Interlocked.Increment(ref calls));
            await monitor.Started;
            if (benchmark) await Measure("Watching");
            for (int i = 0; i < 50; i++) File.AppendAllText(path, "more");
            await Task.Delay(4700);
            Assert.Equal(0, Volatile.Read(ref calls));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ManualRelaunchRequestsOpenAndSignInDuplicateStaysHidden()
    {
        string name = @"Local\SteamSync.Test." + Guid.NewGuid();
        using var owner = SteamSync.UI.Program.ClaimSession(name, ["--tray"]);
        Assert.NotNull(owner);
        Assert.Null(SteamSync.UI.Program.ClaimSession(name, ["--TRAY"]));
        Assert.False(owner.WaitOne(0));
        Assert.Null(SteamSync.UI.Program.ClaimSession(name, []));
        Assert.True(owner.WaitOne(0));
    }

    [Fact]
    public void RegisterOnlyOnFirstManualLaunchWithoutExistingEntry()
    {
        Assert.True(StartupRegistration.ShouldRegister(false, false, false));
        Assert.False(StartupRegistration.ShouldRegister(true, false, false));
        Assert.False(StartupRegistration.ShouldRegister(false, true, false));
        Assert.False(StartupRegistration.ShouldRegister(false, false, true));
        Assert.Equal("\"C:\\Steam Sync\\SteamSync.UI.exe\" --tray",
            StartupRegistration.Command(@"C:\Steam Sync\SteamSync.UI.exe"));
        Assert.Throws<ArgumentException>(() => StartupRegistration.Command("app\" --extra"));
    }

    [Fact]
    public async Task BurstTriggersOneScopedScanWithoutPollingOtherRoots()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-Watch-");
        try
        {
            var a = root.CreateSubdirectory("a").FullName;
            var b = root.CreateSubdirectory("b").FullName;
            var settings = new AppSettings
            {
                DetectEpic = false, DetectGog = false, DetectUbisoft = false,
                CustomScanDirectories = [a, b]
            };
            await using var log = new SyncLogger(false);
            var ready = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            using var monitor = new InventoryMonitor(settings, log, batch =>
            {
                Interlocked.Increment(ref calls);
                ready.TrySetResult(batch);
            });
            await monitor.Started;
            for (int i = 0; i < 50; i++) File.WriteAllText(Path.Combine(a, $"{i}.tmp"), "test");
            var changed = await ready.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal(a, Assert.Single(changed));
            var service = InventoryMonitor.CreateDetection(settings, log, [a, a, "Epic", root.FullName]);
            await service.DetectAllGamesAsync();
            Assert.Equal(a, Assert.Single(service.CompletedSources));
            Assert.Empty(service.IncompleteSources);
            monitor.Dispose();
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task WatchFiltersNoiseAndStopsOnDispose()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-Filter-");
        try
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watch = new InventoryWatch(root.FullName, "*.item",
                () => changed.TrySetResult(), ex => changed.TrySetException(ex));
            File.WriteAllText(Path.Combine(root.FullName, "ignored.log"), "test");
            await Task.Delay(150);
            Assert.False(changed.Task.IsCompleted);
            Directory.CreateDirectory(Path.Combine(root.FullName, "game.item"));
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            watch.Dispose();
            watch.Dispose();
            Assert.Throws<ArgumentException>(() =>
                new InventoryWatch(Path.Combine(root.FullName, "missing"), "*", () => { }, _ => { }));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task WatchSupportsSubdirectoriesAndCustomAcceptFilter()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-SubWatch-");
        try
        {
            var nested = root.CreateSubdirectory("nested");
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watch = new InventoryWatch(root.FullName, "*",
                () => changed.TrySetResult(), ex => changed.TrySetException(ex),
                includeSubdirectories: true,
                accept: path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                                path.EndsWith(".mfst", StringComparison.OrdinalIgnoreCase));
            var tmp = Path.Combine(nested.FullName, "manifest.tmp");
            File.WriteAllText(tmp, "{}");
            await Task.Delay(150);
            Assert.False(changed.Task.IsCompleted);
            File.Move(tmp, Path.Combine(nested.FullName, "manifest.json"));
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task CreateDetectionRegistersNewLaunchersAndOnlySourcesFiltersCustomRoots()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-Scope-");
        try
        {
            var a = root.CreateSubdirectory("a").FullName;
            var b = root.CreateSubdirectory("b").FullName;
            var settings = new AppSettings
            {
                DetectEpic = false, DetectGog = false, DetectUbisoft = false,
                DetectEa = true, DetectBattleNet = false, DetectRockstar = true,
                CustomScanDirectories = [a, b]
            };
            await using var log = new SyncLogger(false);
            var service = InventoryMonitor.CreateDetection(settings, log, ["EA", "BattleNet", "Rockstar", a]);
            var names = service.RegisteredPlatforms;
            Assert.Contains("EA", names);
            Assert.Contains("Rockstar", names);
            Assert.DoesNotContain("BattleNet", names);
            Assert.Contains("Custom", names);

            var ready = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var monitor = new InventoryMonitor(settings, log, batch => ready.TrySetResult(batch), onlySources: [a]);
            await monitor.Started;
            File.WriteAllText(Path.Combine(b, "ignored.txt"), "x");
            await Task.Delay(250);
            File.WriteAllText(Path.Combine(a, "trigger.txt"), "x");
            var batch = await ready.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal(a, Assert.Single(batch));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PendingInstallAutoWatchTracksOnlyCheckedEligibleSources()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-PendingWatch-");
        try
        {
            var settings = new SteamSync.Core.Data.SettingsStore(Path.Combine(root.FullName, "settings.json"));
            settings.Save(s =>
            {
                s.AutoSyncEnabled = false;
                s.IncludeUninstalledGames = true;
                s.DetectEpic = s.DetectGog = s.DetectUbisoft = s.DetectXbox = false;
                s.DetectEa = true;
                s.DetectBattleNet = true;
                s.DetectRockstar = true;
            });
            await using var log = new SyncLogger(false);
            var workflow = new LibraryWorkflow(root.FullName, log);
            using (var db = workflow.OpenDatabase())
            {
                var repo = new SteamSync.Core.Data.GameRepository(db);
                repo.Insert(new DetectedGame
                {
                    Title = "Uninstalled EA", Platform = "EA", SourcePlatform = "EA", SourceId = "Origin.OFR.50.0001",
                    IsOwned = true, IsInstalled = false, IsSelected = false
                });
                repo.Insert(new DetectedGame
                {
                    Title = "Installing BNet", Platform = "BattleNet", SourcePlatform = "BattleNet", SourceId = "PRO",
                    IsOwned = true, IsInstalled = false, IsInstalling = true, IsSelected = false
                });
            }
            var vm = new SteamSync.UI.ViewModels.GameListViewModel(settings, root.FullName, log, workflow);
            vm.ConfigureAutomation();
            await vm.LoadAsync();
            Assert.Equal("", vm.MonitorKey);

            var ea = vm.Games.Single(g => g.Platform == "EA");
            var bnet = vm.Games.Single(g => g.Platform == "BattleNet");
            ea.IsSelected = true;
            Assert.Equal("pending:EA", vm.MonitorKey);

            bnet.IsSelected = true;
            Assert.Equal("pending:BattleNet,EA", vm.MonitorKey);

            vm.IncludeUninstalledGames = false;
            Assert.Equal("pending:BattleNet", vm.MonitorKey);

            vm.PauseMonitoring(true);
            Assert.Equal("", vm.MonitorKey);

            vm.PauseMonitoring(false);
            Assert.Equal("pending:BattleNet", vm.MonitorKey);

            bnet.IsSelected = false;
            Assert.Equal("", vm.MonitorKey);
            await vm.ShutdownAsync();
        }
        finally { root.Delete(true); }
    }
}
