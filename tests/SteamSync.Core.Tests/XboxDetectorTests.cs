using SteamSync.Core.Detection;

namespace SteamSync.Core.Tests;

public class XboxDetectorTests
{
    [Fact]
    public void Properties_ReturnExpectedPlatformAndName()
    {
        var detector = new XboxDetector();
        Assert.Equal("Xbox (Installed)", detector.Name);
        Assert.Equal("Xbox", detector.PlatformId);
    }

    [Fact]
    public async Task DetectGamesAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var detector = new XboxDetector();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await detector.DetectGamesAsync(cts.Token);
        });
    }
}
