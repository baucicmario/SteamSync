using SteamSync.Core.Detection;

namespace SteamSync.Core.Tests;

public class UbisoftDetectorTests
{
    [Fact]
    public void Properties_ReturnExpectedPlatformAndName()
    {
        var detector = new UbisoftDetector();
        Assert.Equal("Ubisoft Connect", detector.Name);
        Assert.Equal("Ubisoft", detector.PlatformId);
    }

    [Fact]
    public async Task DetectGamesAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var detector = new UbisoftDetector();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await detector.DetectGamesAsync(cts.Token);
        });
    }
}
