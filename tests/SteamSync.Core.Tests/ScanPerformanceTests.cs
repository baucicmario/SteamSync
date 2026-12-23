using System.Diagnostics;
using SteamSync.Core.Detection;
using SteamSync.Core.Logging;
using Xunit.Abstractions;

namespace SteamSync.Core.Tests;

public class ScanPerformanceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task CustomInventoryColdAndWarm()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-scan-");
        try
        {
            int count = Environment.GetEnvironmentVariable("STEAMSYNC_SCAN_BENCH") == "1" ? 100 : 3;
            var library = root.CreateSubdirectory("games");
            for (int i = 0; i < count; i++)
            {
                var game = library.CreateSubdirectory($"Example {i}/bin");
                File.Copy(typeof(ScanPerformanceTests).Assembly.Location, Path.Combine(game.FullName, "play.exe"));
                for (int n = 0; n < 100; n++) File.WriteAllText(Path.Combine(game.FullName, $"asset{n}.dat"), "");
            }
            for (int pass = 0; pass < 2; pass++)
            {
                var log = new SyncLogger(false);
                var detection = new GameDetectionService(log) { CachePath = Path.Combine(root.FullName, "cache") };
                detection.RegisterDetector(new CustomFolderScanner([library.FullName], log));
                var timer = Stopwatch.StartNew();
                var games = await detection.DetectAllGamesAsync();
                output.WriteLine($"pass={pass} games={games.Count} ms={timer.ElapsedMilliseconds} hits={detection.CacheHits}");
                Assert.Contains(library.FullName, log.FullLogText);
                Assert.Contains($"{count * 101} files", log.FullLogText);
                Assert.Contains($"Metadata hits {pass * count}, misses {(1 - pass) * count}", log.FullLogText);
                output.WriteLine(log.FullLogText);
                Assert.Equal(count, games.Count);
                Assert.Equal(pass * count, detection.CacheHits);
            }
        }
        finally { root.Delete(true); }
    }
}
