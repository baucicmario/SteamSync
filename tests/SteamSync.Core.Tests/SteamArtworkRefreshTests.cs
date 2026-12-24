using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SteamSync.Core.Artwork;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;

namespace SteamSync.Core.Tests;

public class SteamArtworkRefreshTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSync-Live-");
    private readonly SyncLogger _log = new(false);
    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProtocolChecksReplyIdAndRejectsSteamExceptions(bool accepted)
    {
        using var socket = new FixtureSocket(accepted);
        Assert.Equal(accepted, await SteamArtworkRefresh.SendArtworkAsync(socket, 7, 0x80000001, 2, [1, 2, 3], default));
        using var message = JsonDocument.Parse(socket.Request);
        var root = message.RootElement;
        Assert.Equal(7, root.GetProperty("id").GetInt32());
        var args = root.GetProperty("params");
        Assert.True(args.GetProperty("awaitPromise").GetBoolean());
        Assert.Contains("""SetCustomArtworkForApp(2147483649, "AQID", "png", 2)""",
            args.GetProperty("expression").GetString());
    }

    private sealed class FixtureSocket(bool accepted) : WebSocket
    {
        private int _part;
        public string Request = "";
        public override WebSocketState State => WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus status, string? reason, CancellationToken token) =>
            throw new NotSupportedException();
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? reason, CancellationToken token) =>
            throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            Request = Encoding.UTF8.GetString(buffer);
            return Task.CompletedTask;
        }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var text = _part++ switch
            {
                0 => """{"id":6,"result":{}}""",
                1 => """{"id":7,"result":""",
                _ => accepted ? """{"result":{"value":true}}}""" : """{"exceptionDetails":{}}}"""
            };
            var size = Encoding.UTF8.GetBytes(text, buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(size, WebSocketMessageType.Text, _part != 2));
        }
    }

    [Theory]
    [InlineData("Valve Steam Client", "steamloopback.host", "127.0.0.1:8080", true)]
    [InlineData("Chrome", "steamloopback.host", "127.0.0.1:8080", false)]
    [InlineData("Valve Steam Client", "steamloopback.host.example", "127.0.0.1:8080", false)]
    [InlineData("Valve Steam Client", "steamloopback.host", "127.0.0.1:8081", false)]
    [InlineData("Valve Steam Client", "steamloopback.host", "example.org:8080", false)]
    public void RequiresSteamContextAndLocalSocket(string agent, string host, string address, bool valid)
    {
        var version = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["User-Agent"] = agent });
        var targets = JsonSerializer.SerializeToElement(new[] { new
        {
            type = "page", title = "SharedJSContext", url = $"https://{host}/index.html",
            webSocketDebuggerUrl = $"ws://{address}/devtools/page/123"
        }});
        Assert.Equal(valid, SteamArtworkRefresh.Target(version, targets) != null);
    }

    [Fact]
    public async Task LaterSyncRetriesFailedRepaintsWithoutRewritingOrOverridingEditedFiles()
    {
        var grid = _root.CreateSubdirectory("1/config/grid").FullName;
        const uint id = 0x80000001;
        using var provider = new BenchmarkFixture(1);
        var game = new DetectedGame { SteamAppId = id, SteamGridDbId = 1, IsInstalled = true, Title = "Fixture 00001" };
        using (var offline = new SteamArtworkRefresh(_log, () => "1", (_, _, _, _) => throw new IOException()))
        using (var first = new MediaService("fixture", _root.FullName, _log, provider) { LiveRefresh = offline })
        {
            await first.SyncArtworkAsync([game], [grid]);
            Assert.Equal(4, offline.Pending);
            Assert.Equal(5, first.GridWrites);
        }

        string poster = Path.Combine(grid, id + "p.png");
        File.WriteAllText(poster, "custom");
        var calls = new List<int>();
        using var connected = new SteamArtworkRefresh(_log, () => "1", (_, slot, _, _) =>
        {
            calls.Add(slot);
            return Task.FromResult(true);
        });
        using var media = new MediaService("fixture", _root.FullName, _log, provider) { LiveRefresh = connected };
        await media.SyncArtworkAsync([game], [grid]);
        Assert.Equal(new[] { 3, 1, 2 }, calls);
        await media.SyncArtworkAsync([game], [grid]);
        Assert.Equal(3, calls.Count);
        media.ReplayOnly = true;
        await media.SyncArtworkAsync([game], [grid]);
        Assert.Equal(new[] { 3, 1, 2, 3, 1, 2 }, calls);
        Assert.Equal("custom", File.ReadAllText(poster));
        Assert.Equal(0, media.GridWrites + media.VariantsGenerated);
        Assert.Equal(5, provider.Downloads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedFilesOnlyAndTransportFailurePreservesFileFallback(bool success)
    {
        var first = _root.CreateSubdirectory("1/config/grid").FullName;
        var other = _root.CreateSubdirectory("2/config/grid").FullName;
        const uint id = 0x80000001;
        var calls = new List<(uint id, int slot)>();
        using var refresh = new SteamArtworkRefresh(_log, () => "1", (actual, slot, bytes, token) =>
        {
            calls.Add((actual, slot));
            if (!success) throw new IOException("unavailable");
            return Task.FromResult(true);
        });
        using var provider = new BenchmarkFixture(1);
        using var media = new MediaService("fixture", _root.FullName, _log, provider) { LiveRefresh = refresh };
        var game = new DetectedGame { SteamAppId = id, SteamGridDbId = 1, IsInstalled = true, Title = "Fixture 00001" };
        await media.SyncArtworkAsync([game], [first, other]);
        Assert.Equal(10, media.GridWrites);
        Assert.Equal(success ? 4 : 1, calls.Count);
        Assert.Equal(success ? 4 : 0, refresh.Accepted);
        if (success) Assert.Equal(new[] { 0, 3, 1, 2 }, calls.Select(c => c.slot));
        Assert.All(calls, c => Assert.Equal(id, c.id));
        Assert.Equal(0, media.Failures);
        await media.SyncArtworkAsync([game], [first, other]);
        Assert.Equal(success ? 4 : 1, calls.Count);
        Assert.Equal(10, media.GridWrites);
        Assert.Equal(5, Directory.GetFiles(first).Length);
        Assert.Equal(5, Directory.GetFiles(other).Length);
    }
}
