using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SteamSync.Core.Detection;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using Xunit;

namespace SteamSync.Core.Tests;

public class GameDetectionServiceTests
{
    private class MockDetector : IGameDetector
    {
        public string Name => "Mock Launcher";
        public string PlatformId => "Mock";

        public Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
        {
            var games = new List<DetectedGame>
            {
                new DetectedGame
                {
                    Title = "Installed Game A",
                    Platform = "Mock",
                    IsInstalled = true,
                    IsOwned = true,
                    ExePath = "C:\\Games\\GameA\\game.exe"
                },
                new DetectedGame
                {
                    Title = "Uninstalled Game B",
                    Platform = "Mock",
                    IsInstalled = false,
                    IsOwned = true
                }
            };

            return Task.FromResult<IReadOnlyList<DetectedGame>>(games);
        }
    }

    [Fact]
    public void ConfigureDefaults_SetsIncludeUninstalledGamesFromSettings()
    {
        var service = new GameDetectionService(new SyncLogger(false));
        var settings = new AppSettings { IncludeUninstalledGames = false };

        service.ConfigureDefaults(settings);

        Assert.False(service.IncludeUninstalledGames);
    }

    [Fact]
    public async Task DetectAllGamesAsync_WhenIncludeUninstalledIsFalse_FiltersOutUninstalledGames()
    {
        var service = new GameDetectionService(new SyncLogger(false));
        service.IncludeUninstalledGames = false;
        service.RegisterDetector(new MockDetector());

        var result = await service.DetectAllGamesAsync();

        Assert.Single(result);
        Assert.Equal("Installed Game A", result[0].Title);
        Assert.True(result[0].IsInstalled);
    }

    [Fact]
    public async Task DetectAllGamesAsync_WhenIncludeUninstalledIsTrue_IncludesUninstalledGames()
    {
        var service = new GameDetectionService(new SyncLogger(false));
        service.IncludeUninstalledGames = true;
        service.RegisterDetector(new MockDetector());

        var result = await service.DetectAllGamesAsync();

        Assert.Equal(2, result.Count);
        Assert.Contains(result, g => g.Title == "Installed Game A" && g.IsInstalled);
        Assert.Contains(result, g => g.Title == "Uninstalled Game B" && !g.IsInstalled);
    }

    [Fact]
    public async Task FailureDoesNotDiscardOtherSources()
    {
        var log = new SyncLogger(false);
        var service = new GameDetectionService(log);
        service.RegisterDetector(new FailingDetector());
        service.RegisterDetector(new MockDetector());
        Assert.Contains(await service.DetectAllGamesAsync(), game => game.IsInstalled);
        Assert.Contains("fixture failure", log.FullLogText);
    }

    private sealed class FailingDetector : IGameDetector
    {
        public string Name => "Broken";
        public string PlatformId => Name;
        public Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
            => throw new IOException("fixture failure");
    }
}
