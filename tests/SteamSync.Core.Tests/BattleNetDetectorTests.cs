using SteamSync.Core.Detection;

namespace SteamSync.Core.Tests;

public class BattleNetDetectorTests
{
    [Fact]
    public void Properties_ReturnExpectedPlatformAndName()
    {
        var detector = new BattleNetDetector();
        Assert.Equal("Battle.net", detector.Name);
        Assert.Equal("BattleNet", detector.PlatformId);
    }

    [Fact]
    public async Task DetectGamesAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var detector = new BattleNetDetector();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await detector.DetectGamesAsync(cts.Token);
        });
    }
}
