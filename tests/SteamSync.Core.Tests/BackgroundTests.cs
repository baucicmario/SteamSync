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
}
