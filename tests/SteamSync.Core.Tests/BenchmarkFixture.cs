using SteamSync.Core.Detection;
using SteamSync.Core.Models;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SteamSync.Core.Tests;

// No real network, launcher, account or game files. Stable inputs for both snapshots.
internal sealed class BenchmarkFixture(int count) : HttpMessageHandler, IGameDetector
{
    public string Name => "Fixture";
    public string PlatformId => Name;
    public int Store, Grid, Downloads;
    public static readonly byte[] Image = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    public Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<DetectedGame>>(Enumerable.Range(1, count).Select(i =>
            new DetectedGame { Title = $"Fixture {i:D5}", Platform = Name, IsInstalled = true,
                IsOwned = true, ExePath = $@"C:\Fixtures\{i}\game.exe" }).ToList());

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        var path = Uri.UnescapeDataString(uri.PathAndQuery);
        if (uri.Host == "cdn.steamgriddb.com")
        {
            Interlocked.Increment(ref Downloads);
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(Image)
                { Headers = { ContentType = new("image/png") } } });
        }
        var id = int.Parse(Regex.Match(path, @"(?:Fixture[ +]|appids=|steam/|game/)(\d+)").Groups[1].Value);
        var name = $"Fixture {id:D5}";
        object result;
        if (uri.Host == "store.steampowered.com")
        {
            Interlocked.Increment(ref Store);
            result = path.Contains("appdetails")
                ? new Dictionary<int, object> { [id] = new { success = true, data = new { name, type = "game", categories = new[] { new { id = 2 } } } } }
                : new { total = 1, items = new[] { new { id, name, type = "app" } } };
        }
        else
        {
            Interlocked.Increment(ref Grid);
            var match = new { id, name, verified = true };
            result = path.Contains("/games/steam/") ? new { success = true, data = match }
                : path.Contains("/search/") ? new { success = true, data = new[] { match } }
                : new { success = true, data = new[] { new { id, score = 1, url = $"https://cdn.steamgriddb.com/{id}/{uri.Segments[3]}/{(path.Contains("600x900") ? "portrait" : "image")}.png", mime = "image/png" } } };
        }
        return Task.FromResult(new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(result)) });
    }
}
