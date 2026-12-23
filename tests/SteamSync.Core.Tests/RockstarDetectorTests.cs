using SteamSync.Core.Detection;

namespace SteamSync.Core.Tests;

public class RockstarDetectorTests
{
    [Fact]
    public void Properties_ReturnExpectedPlatformAndName()
    {
        var detector = new RockstarDetector();
        Assert.Equal("Rockstar Games", detector.Name);
        Assert.Equal("Rockstar", detector.PlatformId);
    }

    [Fact]
    public void KnownRockstarGames_ContainsCoreTitles()
    {
        Assert.True(RockstarDetector.KnownRockstarGames.ContainsKey("gta5"));
        Assert.True(RockstarDetector.KnownRockstarGames.ContainsKey("gta5_gen9"));
        Assert.True(RockstarDetector.KnownRockstarGames.ContainsKey("rdr2"));
        Assert.True(RockstarDetector.KnownRockstarGames.ContainsKey("gtasa"));
        Assert.True(RockstarDetector.KnownRockstarGames.ContainsKey("lanoirevr"));
        Assert.True(RockstarDetector.KnownRockstarGames["lanoirevr"].IsVR);
    }

    [Fact]
    public async Task DetectGamesAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var detector = new RockstarDetector();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await detector.DetectGamesAsync(cts.Token);
        });
    }
}
