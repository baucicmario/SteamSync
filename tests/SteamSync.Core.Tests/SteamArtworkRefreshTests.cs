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

    [Fact]
    public void CurrentProfileUsesInjectedActiveProfile()
    {
        string? profile = "42";
        using var refresh = new SteamArtworkRefresh(_log, () => profile);
        Assert.Equal("42", refresh.CurrentProfile);
        profile = "99";
        Assert.Equal("99", refresh.CurrentProfile);
        profile = null;
        Assert.Null(refresh.CurrentProfile);
    }

    [Fact]
    public async Task AddShortcutProtocolReturnsHighBitIdAndEscapesInputs()
    {
        using var socket = new ScriptedSocket(
            ("""{"id":0,"result":{}}""", WebSocketMessageType.Text, true),
            ("""{"id":1,"result":{"result":""", WebSocketMessageType.Text, false),
            ("""{"value":2147483649}}}""", WebSocketMessageType.Text, true));
        using var refresh = new SteamArtworkRefresh(_log, () => "1", connect: _ => Task.FromResult<WebSocket>(socket));
        var shortcut = new SteamShortcut
        {
            AppId = 0x80000005u,
            AppName = "Game \"A\"\\${test}\n",
            Exe = @"C:\Games\A""B\game.exe",
            StartDir = @"C:\Games\A""B",
            LaunchOptions = "--flag=\"1\"",
            Icon = @"C:\Icons\icon.png",
            OpenVr = 1
        };

        var added = await refresh.AddShortcutAsync("1", shortcut, [0x80000010u, 0x80000011u], default);

        Assert.Equal(0x80000001u, added);
        Assert.Single(socket.Requests);
        using var message = JsonDocument.Parse(socket.Requests[0]);
        var root = message.RootElement;
        Assert.Equal(1, root.GetProperty("id").GetInt32());
        Assert.Equal("Runtime.evaluate", root.GetProperty("method").GetString());
        var args = root.GetProperty("params");
        Assert.True(args.GetProperty("awaitPromise").GetBoolean());
        Assert.True(args.GetProperty("returnByValue").GetBoolean());
        var expr = args.GetProperty("expression").GetString()!;
        Assert.Contains(JsonSerializer.Serialize(shortcut.AppName), expr);
        Assert.Contains(JsonSerializer.Serialize(shortcut.Exe), expr);
        Assert.Contains(JsonSerializer.Serialize(shortcut.StartDir), expr);
        Assert.Contains(JsonSerializer.Serialize(shortcut.LaunchOptions), expr);
        Assert.Contains(JsonSerializer.Serialize(shortcut.Icon), expr);
        Assert.Contains("const requestedId = 2147483653;", expr);
        Assert.Contains("new Set([2147483664,2147483665])", expr);
        Assert.Contains("g_AccountID", expr);
        Assert.Contains("g_steamID", expr);
        Assert.Contains("appStore", expr);
        Assert.Contains("allApps", expr);
        Assert.Contains("AddShortcut", expr);
        Assert.Contains("SetShortcutName", expr);
        Assert.Contains("SetShortcutExe", expr);
        Assert.Contains("SetShortcutStartDir", expr);
        Assert.Contains("SetShortcutLaunchOptions", expr);
        Assert.Contains("SetShortcutIcon", expr);
        Assert.Contains("SetShortcutIsVR", expr);
        Assert.DoesNotContain("RemoveShortcut", expr);
        Assert.DoesNotContain("SetShortcutTags", expr);
    }

    [Fact]
    public async Task AddShortcutPassesSortAsWhenSet()
    {
        using var socket = new ScriptedSocket(("""{"id":1,"result":{"result":{"value":2147483649}}}""", WebSocketMessageType.Text, true));
        var shortcut = new SteamShortcut
        {
            AppId = 0x80000005u, AppName = "Alpha", Exe = @"C:\Games\a.exe", SortAs = "zzzzzzzzz Alpha"
        };
        Assert.Equal(0x80000001u, await SteamArtworkRefresh.SendAddShortcutAsync(socket, 1, "1", shortcut, [], default));
        var expr = JsonDocument.Parse(socket.Requests[0]).RootElement
            .GetProperty("params").GetProperty("expression").GetString()!;
        Assert.Contains("""const sortAs = "zzzzzzzzz Alpha";""", expr);
        Assert.Contains("SetShortcutSortAs", expr);
    }

    [Fact]
    public async Task SetShortcutSortAsProtocolGuardsAndEscapesInputs()
    {
        using var socket = new ScriptedSocket(("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true));
        using var refresh = new SteamArtworkRefresh(_log, () => "1", connect: _ => Task.FromResult<WebSocket>(socket));
        const string title = "Game \"A\"\\${test}";
        const string sortAs = "zzzzzzzzz Game \"A\"\\${test}";

        Assert.True(await refresh.SetShortcutSortAsAsync("1", 0x80000001u, title, sortAs, default));
        var expr = JsonDocument.Parse(socket.Requests[0]).RootElement
            .GetProperty("params").GetProperty("expression").GetString()!;
        Assert.Contains("""const expectedProfile = "1";""", expr);
        Assert.Contains("const expectedId = 2147483649;", expr);
        Assert.Contains($"const expectedTitle = {JsonSerializer.Serialize(title)};", expr);
        Assert.Contains($"const sortAs = {JsonSerializer.Serialize(sortAs)};", expr);
        Assert.Contains("app.BIsShortcut() !== true", expr);
        Assert.Contains("app.display_name !== expectedTitle", expr);
        Assert.Contains("typeof apps?.SetShortcutSortAs !== \"function\"", expr);
        Assert.Contains("await apps.SetShortcutSortAs(expectedId, sortAs)", expr);

        Assert.False(await refresh.SetShortcutSortAsAsync("2", 0x80000001u, title, sortAs, default));
        Assert.False(await refresh.SetShortcutSortAsAsync("1", 123u, title, sortAs, default));
        Assert.False(await refresh.SetShortcutSortAsAsync("1", 0x80000001u, " ", sortAs, default));
        Assert.False(await refresh.SetShortcutSortAsAsync("1", 0x80000001u, title, "bad\0sort", default));
        Assert.Single(socket.Requests);
    }

    [Theory]
    [InlineData("""{"id":1,"result":{"result":{"value":0}}}""", 0L)]
    [InlineData("""{"id":1,"result":{"result":{"value":2147483649}}}""", 2147483649L)]
    [InlineData("""{"id":1,"result":{"result":{"value":false}}}""", -1L)]
    [InlineData("""{"id":1,"result":{"result":{"type":"undefined"}}}""", -1L)]
    [InlineData("""{"id":1,"result":{"result":{"value":null}}}""", -1L)]
    [InlineData("""{"id":1,"result":{"result":{"value":123}}}""", -1L)]
    [InlineData("""{"id":1,"result":{"result":{"value":-1}}}""", -1L)]
    [InlineData("""{"id":1,"result":{"result":{"value":"2147483649"}}}""", -1L)]
    [InlineData("""{"id":1,"result":{"exceptionDetails":{}}}""", -1L)]
    [InlineData("""{"id":1,"error":{"code":-32000}}""", -1L)]
    public async Task AddShortcutProtocolMapsRepliesAndErrors(string payload, long expected)
    {
        using var socket = new ScriptedSocket((payload, WebSocketMessageType.Text, true));
        var shortcut = new SteamShortcut { AppName = "Test", Exe = @"C:\Test\app.exe" };
        var result = await SteamArtworkRefresh.SendAddShortcutAsync(socket, 1, "1", shortcut, [], default);
        Assert.Equal(expected < 0 ? null : (uint?)expected, result);
    }

    [Fact]
    public async Task AddShortcutExpressionEnforcesInventoryGuardsAndPostAddProfileChecks()
    {
        using var socket = new ScriptedSocket(("""{"id":1,"result":{"result":{"value":2147483649}}}""", WebSocketMessageType.Text, true));
        var shortcut = new SteamShortcut { AppName = "Test", Exe = @"C:\Test\app.exe" };

        var result = await SteamArtworkRefresh.SendAddShortcutAsync(socket, 1, "1", shortcut, [], default);

        Assert.Equal(0x80000001u, result);
        var expr = JsonDocument.Parse(socket.Requests[0]).RootElement
            .GetProperty("params").GetProperty("expression").GetString()!;
        Assert.Contains("store.m_bIsInitialized !== true", expr);
        Assert.DoesNotContain("allApps.length === 0", expr);
        var inventoryStart = expr.IndexOf("for (const app of allApps)", StringComparison.Ordinal);
        var addIndex = expr.IndexOf("await apps.AddShortcut(", StringComparison.Ordinal);
        Assert.True(inventoryStart > 0 && addIndex > inventoryStart);
        var inventoryGuard = expr[inventoryStart..addIndex];
        Assert.DoesNotMatch(@"\bcontinue\b", inventoryGuard);
        Assert.Contains("app.appid <= 0 || app.appid > 0xFFFFFFFF", inventoryGuard);
        Assert.DoesNotContain("added === 0 || added === false || added == null", expr);
        Assert.Contains("added < 0x80000000 || added > 0xFFFFFFFF", expr);
        var setterLoopIndex = expr.IndexOf("await apps[method](id, arg)", StringComparison.Ordinal);
        var postAddCheck = expr.IndexOf("accountId() !== expectedProfile", addIndex, StringComparison.Ordinal);
        var loopCheck = expr.IndexOf("accountId() !== expectedProfile", postAddCheck + 1, StringComparison.Ordinal);
        Assert.True(addIndex > 0 && postAddCheck > addIndex && postAddCheck < setterLoopIndex);
        Assert.True(loopCheck > postAddCheck && loopCheck < setterLoopIndex);
        Assert.Contains("return accountId() === expectedProfile ? id : null;", expr);
    }

    [Fact]
    public async Task AddShortcutRejectsNonTextOversizedAndUnmatchedStreams()
    {
        var shortcut = new SteamShortcut { AppName = "Test", Exe = @"C:\Test\app.exe" };

        using (var closed = new ScriptedSocket(("", WebSocketMessageType.Close, true)))
            Assert.Null(await SteamArtworkRefresh.SendAddShortcutAsync(closed, 1, "1", shortcut, [], default));

        var unmatched = Enumerable.Range(0, 16)
            .Select(_ => ("""{"id":99,"result":{}}""", WebSocketMessageType.Text, true))
            .ToArray();
        using (var noisy = new ScriptedSocket(unmatched))
            Assert.Null(await SteamArtworkRefresh.SendAddShortcutAsync(noisy, 1, "1", shortcut, [], default));

        var fullBuffer = new string('a', 65536);
        using var oversized = new ScriptedSocket(
            (fullBuffer, WebSocketMessageType.Text, false),
            ("a", WebSocketMessageType.Text, true));
        Assert.Null(await SteamArtworkRefresh.SendAddShortcutAsync(oversized, 1, "1", shortcut, [], default));
    }

    [Fact]
    public async Task AddShortcutReturnsZeroOnProfileMismatchAndConnectionFailureWithoutRetry()
    {
        var shortcut = new SteamShortcut { AppName = "Test", Exe = @"C:\Test\app.exe" };
        int connects = 0;

        using (var mismatchBefore = new SteamArtworkRefresh(_log, () => "2", connect: _ =>
        {
            connects++;
            throw new InvalidOperationException();
        }))
        {
            Assert.Equal(0u, await mismatchBefore.AddShortcutAsync("1", shortcut, [], default));
            Assert.Equal(0, connects);
        }

        string active = "1";
        using var socket = new ScriptedSocket();
        using (var mismatchAfterConnect = new SteamArtworkRefresh(_log, () => active, connect: _ =>
        {
            connects++;
            active = "2";
            return Task.FromResult<WebSocket>(socket);
        }))
        {
            Assert.Equal(0u, await mismatchAfterConnect.AddShortcutAsync("1", shortcut, [], default));
            Assert.Equal(1, connects);
            Assert.Empty(socket.Requests);
        }

        int failedConnects = 0;
        using var offline = new SteamArtworkRefresh(_log, () => "1", connect: _ =>
        {
            failedConnects++;
            throw new IOException("connection refused");
        });
        Assert.Equal(0u, await offline.AddShortcutAsync("1", shortcut, [], default));
        Assert.Equal(0u, await offline.AddShortcutAsync("1", shortcut, [], default));
        Assert.Equal(1, failedConnects);

        var badId = new SteamShortcut { AppId = 123, AppName = "Bad", Exe = "bad.exe" };
        Assert.Equal(0u, await offline.AddShortcutAsync("1", badId, [], default));
    }

    [Fact]
    public async Task AddShortcutReturnsNullOnTransportExceptionWithoutRetryAndPropagatesCancel()
    {
        var shortcut = new SteamShortcut { AppName = "Test", Exe = @"C:\Test\app.exe" };
        int connects = 0;
        using var throwingSocket = new ScriptedSocket { ThrowOnReceive = new WebSocketException("reset") };
        using var refresh = new SteamArtworkRefresh(_log, () => "1", connect: _ =>
        {
            connects++;
            return Task.FromResult<WebSocket>(throwingSocket);
        });

        Assert.Null(await refresh.AddShortcutAsync("1", shortcut, [], default));
        Assert.Equal(0u, await refresh.AddShortcutAsync("1", shortcut, [], default));
        Assert.Equal(1, connects);
        Assert.Single(throwingSocket.Requests);

        using var cts = new CancellationTokenSource();
        using var cancelSocket = new ScriptedSocket
        {
            OnReceive = (_, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException();
            }
        };
        using var cancelling = new SteamArtworkRefresh(_log, () => "1", connect: _ => Task.FromResult<WebSocket>(cancelSocket));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelling.AddShortcutAsync("1", shortcut, [], cts.Token));
    }

    [Fact]
    public async Task RemoveShortcutProtocolReturnsTrueAndEscapesInputs()
    {
        using var socket = new ScriptedSocket(
            ("""{"id":0,"result":{}}""", WebSocketMessageType.Text, true),
            ("""{"id":1,"result":{"result":""", WebSocketMessageType.Text, false),
            ("""{"value":true}}}""", WebSocketMessageType.Text, true));
        using var refresh = new SteamArtworkRefresh(_log, () => "1", connect: _ => Task.FromResult<WebSocket>(socket));
        const string title = "Game \"A\"\\${test}\n";

        var removed = await refresh.RemoveShortcutAsync("1", 0x80000001u, title, default);

        Assert.True(removed);
        Assert.Single(socket.Requests);
        using var message = JsonDocument.Parse(socket.Requests[0]);
        var root = message.RootElement;
        Assert.Equal(1, root.GetProperty("id").GetInt32());
        Assert.Equal("Runtime.evaluate", root.GetProperty("method").GetString());
        var args = root.GetProperty("params");
        Assert.True(args.GetProperty("awaitPromise").GetBoolean());
        Assert.True(args.GetProperty("returnByValue").GetBoolean());
        var expr = args.GetProperty("expression").GetString()!;
        Assert.Contains("""const expectedProfile = "1";""", expr);
        Assert.Contains("const expectedId = 2147483649;", expr);
        Assert.Contains($"const expectedTitle = {JsonSerializer.Serialize(title)};", expr);
        Assert.Contains("g_AccountID", expr);
        Assert.Contains("g_steamID", expr);
        Assert.Contains("store.m_bIsInitialized !== true", expr);
        Assert.Contains("store.GetAppOverviewByAppID(expectedId)", expr);
        Assert.Contains("app.display_name !== expectedTitle", expr);
        Assert.Contains("app.BIsShortcut() !== true", expr);
        Assert.Contains("await apps.RemoveShortcut(expectedId)", expr);
        Assert.Contains("Date.now() + 1500", expr);
        Assert.Contains("setTimeout", expr);
        Assert.DoesNotContain("allApps", expr);
        Assert.DoesNotContain("AddShortcut", expr);
        Assert.DoesNotContain("SetShortcut", expr);
    }

    [Fact]
    public async Task RemoveShortcutExpressionEnforcesExactOverviewAndPollingGuards()
    {
        using var socket = new ScriptedSocket(("""{"id":1,"result":{"result":{"value":true}}}""", WebSocketMessageType.Text, true));

        var removed = await SteamArtworkRefresh.SendRemoveShortcutAsync(socket, 1, "1", 0x80000001u, "Test", default);

        Assert.True(removed);
        var expr = JsonDocument.Parse(socket.Requests[0]).RootElement
            .GetProperty("params").GetProperty("expression").GetString()!;
        var accountCheck = expr.IndexOf("accountId() !== expectedProfile", StringComparison.Ordinal);
        var overviewLookup = expr.IndexOf("store.GetAppOverviewByAppID(expectedId)", StringComparison.Ordinal);
        var exactAppId = expr.IndexOf("(app.appid >>> 0) !== expectedId", StringComparison.Ordinal);
        var exactTitle = expr.IndexOf("app.display_name !== expectedTitle", StringComparison.Ordinal);
        var isShortcut = expr.IndexOf("app.BIsShortcut() !== true", StringComparison.Ordinal);
        var removeCall = expr.IndexOf("await apps.RemoveShortcut(expectedId)", StringComparison.Ordinal);
        var postRemoveCheck = expr.IndexOf("removed === false || accountId() !== expectedProfile", removeCall, StringComparison.Ordinal);
        var pollLookup = expr.IndexOf("store.GetAppOverviewByAppID(expectedId)", postRemoveCheck, StringComparison.Ordinal);
        var pollAccountCheck = expr.IndexOf("accountId() !== expectedProfile", postRemoveCheck + "removed === false || accountId() !== expectedProfile".Length, StringComparison.Ordinal);
        Assert.True(accountCheck > 0 && overviewLookup > accountCheck);
        Assert.True(exactAppId > overviewLookup && exactTitle > exactAppId && isShortcut > exactTitle && removeCall > isShortcut);
        Assert.True(postRemoveCheck > removeCall && pollAccountCheck > postRemoveCheck && pollLookup > pollAccountCheck);
    }

    [Theory]
    [InlineData("""{"id":1,"result":{"result":{"value":true}}}""", true)]
    [InlineData("""{"id":1,"result":{"result":{"value":false}}}""", false)]
    [InlineData("""{"id":1,"result":{"result":{"type":"undefined"}}}""", false)]
    [InlineData("""{"id":1,"result":{"result":{"value":null}}}""", false)]
    [InlineData("""{"id":1,"result":{"result":{"value":1}}}""", false)]
    [InlineData("""{"id":1,"result":{"result":{"value":"true"}}}""", false)]
    [InlineData("""{"id":1,"result":{"exceptionDetails":{}}}""", false)]
    [InlineData("""{"id":1,"error":{"code":-32000}}""", false)]
    public async Task RemoveShortcutProtocolMapsRepliesAndErrors(string payload, bool expected)
    {
        using var socket = new ScriptedSocket((payload, WebSocketMessageType.Text, true));
        Assert.Equal(expected, await SteamArtworkRefresh.SendRemoveShortcutAsync(socket, 1, "1", 0x80000001u, "Test", default));
    }

    [Fact]
    public async Task RemoveShortcutRejectsNonTextOversizedAndUnmatchedStreams()
    {
        using (var closed = new ScriptedSocket(("", WebSocketMessageType.Close, true)))
            Assert.False(await SteamArtworkRefresh.SendRemoveShortcutAsync(closed, 1, "1", 0x80000001u, "Test", default));

        var unmatched = Enumerable.Range(0, 16)
            .Select(_ => ("""{"id":99,"result":{}}""", WebSocketMessageType.Text, true))
            .ToArray();
        using (var noisy = new ScriptedSocket(unmatched))
            Assert.False(await SteamArtworkRefresh.SendRemoveShortcutAsync(noisy, 1, "1", 0x80000001u, "Test", default));

        var fullBuffer = new string('a', 65536);
        using var oversized = new ScriptedSocket(
            (fullBuffer, WebSocketMessageType.Text, false),
            ("a", WebSocketMessageType.Text, true));
        Assert.False(await SteamArtworkRefresh.SendRemoveShortcutAsync(oversized, 1, "1", 0x80000001u, "Test", default));
    }

    [Fact]
    public async Task RemoveShortcutRejectsInvalidInputsProfileMismatchAndConnectionFailureWithoutRetry()
    {
        int connects = 0;

        using (var mismatchBefore = new SteamArtworkRefresh(_log, () => "2", connect: _ =>
        {
            connects++;
            throw new InvalidOperationException();
        }))
        {
            Assert.False(await mismatchBefore.RemoveShortcutAsync("1", 0x80000001u, "Test", default));
            Assert.False(await mismatchBefore.RemoveShortcutAsync("", 0x80000001u, "Test", default));
            Assert.False(await mismatchBefore.RemoveShortcutAsync("1", 123u, "Test", default));
            Assert.False(await mismatchBefore.RemoveShortcutAsync("1", 0x80000001u, "   ", default));
            Assert.Equal(0, connects);
        }

        string active = "1";
        using var socket = new ScriptedSocket();
        using (var mismatchAfterConnect = new SteamArtworkRefresh(_log, () => active, connect: _ =>
        {
            connects++;
            active = "2";
            return Task.FromResult<WebSocket>(socket);
        }))
        {
            Assert.False(await mismatchAfterConnect.RemoveShortcutAsync("1", 0x80000001u, "Test", default));
            Assert.Equal(1, connects);
            Assert.Empty(socket.Requests);
        }

        Assert.False(await SteamArtworkRefresh.SendRemoveShortcutAsync(socket, 1, "1", 123u, "Test", default));
        Assert.False(await SteamArtworkRefresh.SendRemoveShortcutAsync(socket, 1, "1", 0x80000001u, "", default));
        Assert.Empty(socket.Requests);

        int failedConnects = 0;
        using var offline = new SteamArtworkRefresh(_log, () => "1", connect: _ =>
        {
            failedConnects++;
            throw new IOException("connection refused");
        });
        Assert.False(await offline.RemoveShortcutAsync("1", 0x80000001u, "Test", default));
        Assert.False(await offline.RemoveShortcutAsync("1", 0x80000001u, "Test", default));
        Assert.Equal(1, failedConnects);
    }

    [Fact]
    public async Task RemoveShortcutReturnsFalseOnTransportExceptionWithoutRetryAndPropagatesCancel()
    {
        int connects = 0;
        using var throwingSocket = new ScriptedSocket { ThrowOnReceive = new WebSocketException("reset") };
        using var refresh = new SteamArtworkRefresh(_log, () => "1", connect: _ =>
        {
            connects++;
            return Task.FromResult<WebSocket>(throwingSocket);
        });

        Assert.False(await refresh.RemoveShortcutAsync("1", 0x80000001u, "Test", default));
        Assert.False(await refresh.RemoveShortcutAsync("1", 0x80000001u, "Test", default));
        Assert.Equal(1, connects);
        Assert.Single(throwingSocket.Requests);

        using var cts = new CancellationTokenSource();
        using var cancelSocket = new ScriptedSocket
        {
            OnReceive = (_, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException();
            }
        };
        using var cancelling = new SteamArtworkRefresh(_log, () => "1", connect: _ => Task.FromResult<WebSocket>(cancelSocket));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelling.RemoveShortcutAsync("1", 0x80000001u, "Test", cts.Token));
    }

    internal sealed class ScriptedSocket(params (string Text, WebSocketMessageType Type, bool End)[] frames) : WebSocket
    {
        private readonly Queue<(string Text, WebSocketMessageType Type, bool End)> _frames = new(frames);
        public List<string> Requests { get; } = [];
        public Exception? ThrowOnReceive { get; init; }
        public Func<ArraySegment<byte>, CancellationToken, WebSocketReceiveResult>? OnReceive { get; init; }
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
            Requests.Add(Encoding.UTF8.GetString(buffer));
            return Task.CompletedTask;
        }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            if (OnReceive != null) return Task.FromResult(OnReceive(buffer, ct));
            if (ThrowOnReceive != null) throw ThrowOnReceive;
            var (text, type, end) = _frames.Dequeue();
            var size = Encoding.UTF8.GetBytes(text, buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(size, type, end));
        }
    }
}
