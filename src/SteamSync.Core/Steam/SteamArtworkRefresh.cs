using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Win32;
using SteamSync.Core.Artwork;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;

namespace SteamSync.Core.Steam;

// Optional live repaint and shortcut add via local SharedJSContext. No debugger activation,
// arbitrary endpoints or login data cross this boundary; shortcut payloads are never logged.
internal sealed class SteamArtworkRefresh(SyncLogger log, Func<string?>? activeProfile = null,
    Func<uint, int, byte[], CancellationToken, Task<bool>>? apply = null,
    Func<CancellationToken, Task<WebSocket>>? connect = null) : IDisposable
{
    private static readonly HttpClient Discovery = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    }) { BaseAddress = new Uri("http://127.0.0.1:8080/"), MaxResponseContentBufferSize = 512 * 1024 };

    private static readonly HttpMessageInvoker LocalSocket = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    });

    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebSocket? _socket;
    private bool _failed;
    private int _sequence;
    public int Accepted { get; private set; }

    internal string? CurrentProfile => activeProfile == null ? ActiveProfile() : activeProfile();

    private static string? ActiveProfile()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
        return key?.GetValue("ActiveUser") is int id && id != 0 ? unchecked((uint)id).ToString() : null;
    }

    public int Pending { get; private set; }

    // True means retain a pending repaint. Disk success alone cannot clear it.
    internal async Task<bool> TryRefreshAsync(string path, uint id, string suffix, byte[]? png, string hash, CancellationToken ct)
    {
        int slot = suffix switch { "p" => 0, "_hero" => 1, "_logo" => 2, "" => 3, _ => -1 };
        if (slot < 0 || id < 0x80000000) return false;
        await _gate.WaitAsync(ct);
        try
        {
            var profile = new FileInfo(path).Directory?.Parent?.Parent?.Name;
            if (string.IsNullOrEmpty(profile) || profile != CurrentProfile) return false;
            if (_failed) { Pending++; return true; }
            if ((png?.LongLength ?? new FileInfo(path).Length) > 8 * 1024 * 1024) return false;
            if (png == null)
            {
                png = await File.ReadAllBytesAsync(path, ct);
                if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)) != hash) return false;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            if (apply == null)
            {
                _socket ??= await OpenSocketAsync(timeout.Token);
                if (_socket.State != WebSocketState.Open)
                {
                    _failed = true;
                    Pending++;
                    return true;
                }
            }
            if (profile != CurrentProfile || !ArtworkIndex.SameContent(path, hash)) return false;
            var ok = apply == null ? await SendArtworkAsync(_socket!, ++_sequence, id, slot, png, timeout.Token)
                : await apply(id, slot, png, timeout.Token);
            if (!ok)
            {
                if (Pending++ == 0) log.Log("Artwork", "Steam rejected a live image. Will retry on sync.");
                return true;
            }
            Accepted++;
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ct.ThrowIfCancellationRequested();
            _failed = true;
            Pending++;
            log.Log("Artwork", "Steam live refresh unavailable. Saved files will retry on the next live sync.");
            return true;
        }
        finally { _gate.Release(); }
    }

    private const string AccountGuardScript = """
        const accountId = () => {
            // SharedJSContext exposes the signed-in user on App. Some builds
            // also expose global account IDs. Require all available IDs to agree.
            const ids = new Set();
            if (window.g_AccountID != null) ids.add(String(window.g_AccountID));
            for (const sid of [window.App?.m_CurrentUser?.strSteamID, window.g_steamID]) {
                if (sid == null) continue;
                if (typeof sid !== "string" || !/^\d{17}$/.test(sid)) return null;
                ids.add(String(BigInt(sid) - 76561197960265728n));
            }
            return ids.size === 1 ? ids.values().next().value : null;
        };
        """;

    // Returns high-bit AppID on success, 0 when guaranteed not added, null when unclear or partial.
    internal async Task<uint?> AddShortcutAsync(string profile, SteamShortcut shortcut, uint[] reservedIds, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(profile) || shortcut == null || shortcut.AppId is > 0 and < 0x80000000u)
            return 0u;
        return await RunShortcutCommandAsync<uint?>(profile, 0u, null,
            (socket, sequence, token) => SendAddShortcutAsync(socket, sequence, profile, shortcut, reservedIds, token), ct);
    }

    internal async Task<bool> RemoveShortcutAsync(string profile, uint id, string title, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(profile) || id < 0x80000000u || string.IsNullOrWhiteSpace(title))
            return false;
        return await RunShortcutCommandAsync(profile, false, false,
            (socket, sequence, token) => SendRemoveShortcutAsync(socket, sequence, profile, id, title, token), ct);
    }

    internal async Task<bool> SetShortcutSortAsAsync(string profile, uint id, string title, string sortAs, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(profile) || id < 0x80000000u || string.IsNullOrWhiteSpace(title) ||
            sortAs == null || sortAs.Contains('\0'))
            return false;
        return await RunShortcutCommandAsync(profile, false, false,
            (socket, sequence, token) => SendSetShortcutSortAsAsync(socket, sequence, profile, id, title, sortAs, token), ct);
    }

    private async Task<T> RunShortcutCommandAsync<T>(string profile, T notSentResult, T failedAfterSendResult,
        Func<WebSocket, int, CancellationToken, Task<T>> send, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        var sent = false;
        try
        {
            if (profile != CurrentProfile || _failed) return notSentResult;
            if (_socket != null && _socket.State != WebSocketState.Open)
            {
                _failed = true;
                return notSentResult;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            _socket ??= await OpenSocketAsync(timeout.Token);
            if (_socket.State != WebSocketState.Open)
            {
                _failed = true;
                return notSentResult;
            }
            if (profile != CurrentProfile) return notSentResult;
            sent = true;
            var result = await send(_socket, ++_sequence, timeout.Token);
            if (_socket.State != WebSocketState.Open) _failed = true;
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ct.ThrowIfCancellationRequested();
            _failed = true;
            return sent ? failedAfterSendResult : notSentResult;
        }
        finally { _gate.Release(); }
    }

    internal static Uri? Target(JsonElement version, JsonElement pages)
    {
        if (!version.TryGetProperty("User-Agent", out var agent) ||
            agent.GetString()?.Contains("Valve Steam Client", StringComparison.Ordinal) != true) return null;
        foreach (var page in pages.EnumerateArray())
        {
            if (page.GetProperty("type").GetString() != "page" ||
                page.GetProperty("title").GetString() != "SharedJSContext" ||
                !Uri.TryCreate(page.GetProperty("url").GetString(), UriKind.Absolute, out var origin) ||
                origin.Scheme != "https" || origin.Host != "steamloopback.host" ||
                !Uri.TryCreate(page.GetProperty("webSocketDebuggerUrl").GetString(), UriKind.Absolute, out var ws) ||
                ws.Scheme != "ws" || ws.Host != "127.0.0.1" || ws.Port != 8080 ||
                ws.UserInfo.Length != 0 || ws.Query.Length != 0 || ws.Fragment.Length != 0 ||
                !ws.AbsolutePath.StartsWith("/devtools/page/", StringComparison.Ordinal)) continue;
            return ws;
        }
        return null;
    }

    private async Task<WebSocket> OpenSocketAsync(CancellationToken ct)
    {
        if (connect != null) return await connect(ct);
        using var version = JsonDocument.Parse(await Discovery.GetByteArrayAsync("json/version", ct));
        if (!version.RootElement.TryGetProperty("User-Agent", out var agent) ||
            agent.GetString()?.Contains("Valve Steam Client", StringComparison.Ordinal) != true)
            throw new InvalidDataException();
        using var pages = JsonDocument.Parse(await Discovery.GetByteArrayAsync("json", ct));
        var target = Target(version.RootElement, pages.RootElement) ?? throw new InvalidDataException();
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(target, LocalSocket, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static Task<bool> SendArtworkAsync(WebSocket socket, int sequence, uint id, int slot,
        byte[] png, CancellationToken ct)
    {
        // Only numeric identifiers and locally encoded base64 enter the fixed call.
        var expression = $$"""
            (async () => {
                const apps = window.SteamClient?.Apps;
                if (typeof apps?.SetCustomArtworkForApp !== "function" ||
                    !window.appStore?.GetAppOverviewByAppID?.({{id}})) return false;
                const result = await apps.SetCustomArtworkForApp({{id}}, "{{Convert.ToBase64String(png)}}", "png", {{slot}});
                return result !== false;
            })()
            """;
        return EvaluateAsync(socket, sequence, expression, static value => value.ValueKind == JsonValueKind.True, false, ct);
    }

    internal static Task<uint?> SendAddShortcutAsync(WebSocket socket, int sequence, string profile,
        SteamShortcut shortcut, uint[] reservedIds, CancellationToken ct)
    {
        var expression = $$"""
            (async () => {
                const expectedProfile = {{JsonSerializer.Serialize(profile)}};
                const requestedId = {{shortcut.AppId}};
                const name = {{JsonSerializer.Serialize(shortcut.AppName ?? "")}};
                const exe = {{JsonSerializer.Serialize(shortcut.Exe ?? "")}};
                const startDir = {{JsonSerializer.Serialize(shortcut.StartDir ?? "")}};
                const launchOptions = {{JsonSerializer.Serialize(shortcut.LaunchOptions ?? "")}};
                const icon = {{JsonSerializer.Serialize(shortcut.Icon ?? "")}};
                const sortAs = {{JsonSerializer.Serialize(shortcut.SortAs ?? "")}};
                const isVr = {{(shortcut.OpenVr != 0 ? "true" : "false")}};
                const reserved = new Set({{JsonSerializer.Serialize(reservedIds)}});

                {{AccountGuardScript}}

                if (accountId() !== expectedProfile) return 0;

                const apps = window.SteamClient?.Apps;
                if (typeof apps?.AddShortcut !== "function" ||
                    typeof apps?.SetShortcutName !== "function" ||
                    typeof apps?.SetShortcutExe !== "function" ||
                    typeof apps?.SetShortcutStartDir !== "function" ||
                    typeof apps?.SetShortcutLaunchOptions !== "function")
                    return 0;

                const store = window.appStore;
                const allApps = store?.allApps;
                if (!store || store.m_bIsInitialized !== true || !allApps ||
                    typeof allApps.length !== "number" ||
                    typeof allApps[Symbol.iterator] !== "function")
                    return 0;

                const normalizedName = name.trim().toLowerCase();
                if (!normalizedName) return 0;
                const existingIds = new Set();
                for (const app of allApps) {
                    if (typeof app?.appid !== "number" || !Number.isInteger(app.appid) ||
                        app.appid <= 0 || app.appid > 0xFFFFFFFF)
                        return 0;
                    const aid = app.appid >>> 0;
                    existingIds.add(aid);
                    if (requestedId !== 0 && aid === requestedId) return 0;
                    if (aid >= 0x80000000 && typeof app.display_name === "string" &&
                        app.display_name.trim().toLowerCase() === normalizedName)
                        return 0;
                }

                const added = await apps.AddShortcut(name, exe, startDir, launchOptions);
                if (accountId() !== expectedProfile ||
                    typeof added !== "number" || !Number.isInteger(added) ||
                    added < 0x80000000 || added > 0xFFFFFFFF)
                    return null;
                const id = added >>> 0;
                if (existingIds.has(id) || reserved.has(id)) return null;

                for (const [method, arg] of [
                    ["SetShortcutName", name],
                    ["SetShortcutExe", exe],
                    ["SetShortcutStartDir", startDir],
                    ["SetShortcutLaunchOptions", launchOptions],
                    ...(icon && typeof apps.SetShortcutIcon === "function" ? [["SetShortcutIcon", icon]] : []),
                    ...(sortAs && typeof apps.SetShortcutSortAs === "function" ? [["SetShortcutSortAs", sortAs]] : []),
                    ...(isVr && typeof apps.SetShortcutIsVR === "function" ? [["SetShortcutIsVR", true]] : [])
                ]) {
                    if (accountId() !== expectedProfile || (await apps[method](id, arg)) === false)
                        return null;
                }

                return accountId() === expectedProfile ? id : null;
            })()
            """;
        return EvaluateAsync<uint?>(socket, sequence, expression, static value =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt32(out var id)) return null;
            return id == 0 || id >= 0x80000000u ? id : null;
        }, null, ct);
    }

    internal static Task<bool> SendRemoveShortcutAsync(WebSocket socket, int sequence, string profile,
        uint id, string title, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(profile) || id < 0x80000000u || string.IsNullOrWhiteSpace(title))
            return Task.FromResult(false);

        var expression = $$"""
            (async () => {
                const expectedProfile = {{JsonSerializer.Serialize(profile)}};
                const expectedId = {{id}};
                const expectedTitle = {{JsonSerializer.Serialize(title)}};

                {{AccountGuardScript}}

                if (accountId() !== expectedProfile ||
                    !Number.isInteger(expectedId) || expectedId < 0x80000000 || expectedId > 0xFFFFFFFF ||
                    typeof expectedTitle !== "string" || !expectedTitle)
                    return false;

                const apps = window.SteamClient?.Apps;
                if (typeof apps?.RemoveShortcut !== "function") return false;

                const store = window.appStore;
                if (!store || store.m_bIsInitialized !== true ||
                    typeof store.GetAppOverviewByAppID !== "function")
                    return false;

                const app = store.GetAppOverviewByAppID(expectedId);
                if (!app ||
                    typeof app.appid !== "number" || !Number.isInteger(app.appid) ||
                    app.appid < 0x80000000 || app.appid > 0xFFFFFFFF ||
                    (app.appid >>> 0) !== expectedId ||
                    typeof app.display_name !== "string" || app.display_name !== expectedTitle ||
                    typeof app.BIsShortcut !== "function" || app.BIsShortcut() !== true)
                    return false;

                const removed = await apps.RemoveShortcut(expectedId);
                if (removed === false || accountId() !== expectedProfile) return false;

                const deadline = Date.now() + 1500;
                for (let i = 0; i < 60; i++) {
                    if (accountId() !== expectedProfile || store.m_bIsInitialized !== true ||
                        typeof store.GetAppOverviewByAppID !== "function")
                        return false;
                    if (!store.GetAppOverviewByAppID(expectedId)) return true;
                    const remaining = deadline - Date.now();
                    if (remaining <= 0) return false;
                    await new Promise(resolve => setTimeout(resolve, Math.min(50, remaining)));
                }
                return false;
            })()
            """;
        return EvaluateAsync(socket, sequence, expression, static value => value.ValueKind == JsonValueKind.True, false, ct);
    }

    internal static Task<bool> SendSetShortcutSortAsAsync(WebSocket socket, int sequence, string profile,
        uint id, string title, string sortAs, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(profile) || id < 0x80000000u || string.IsNullOrWhiteSpace(title) ||
            sortAs == null || sortAs.Contains('\0'))
            return Task.FromResult(false);

        var expression = $$"""
            (async () => {
                const expectedProfile = {{JsonSerializer.Serialize(profile)}};
                const expectedId = {{id}};
                const expectedTitle = {{JsonSerializer.Serialize(title)}};
                const sortAs = {{JsonSerializer.Serialize(sortAs)}};

                {{AccountGuardScript}}

                if (accountId() !== expectedProfile ||
                    !Number.isInteger(expectedId) || expectedId < 0x80000000 || expectedId > 0xFFFFFFFF ||
                    typeof expectedTitle !== "string" || !expectedTitle ||
                    typeof sortAs !== "string")
                    return false;

                const apps = window.SteamClient?.Apps;
                if (typeof apps?.SetShortcutSortAs !== "function") return false;

                const store = window.appStore;
                if (!store || store.m_bIsInitialized !== true ||
                    typeof store.GetAppOverviewByAppID !== "function")
                    return false;

                const app = store.GetAppOverviewByAppID(expectedId);
                if (!app ||
                    typeof app.appid !== "number" || !Number.isInteger(app.appid) ||
                    app.appid < 0x80000000 || app.appid > 0xFFFFFFFF ||
                    (app.appid >>> 0) !== expectedId ||
                    typeof app.display_name !== "string" || app.display_name !== expectedTitle ||
                    typeof app.BIsShortcut !== "function" || app.BIsShortcut() !== true)
                    return false;

                const result = await apps.SetShortcutSortAs(expectedId, sortAs);
                return result !== false && accountId() === expectedProfile;
            })()
            """;
        return EvaluateAsync(socket, sequence, expression, static value => value.ValueKind == JsonValueKind.True, false, ct);
    }

    private static async Task<T> EvaluateAsync<T>(WebSocket socket, int sequence, string expression,
        Func<JsonElement, T> map, T failure, CancellationToken ct)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = sequence, method = "Runtime.evaluate",
            @params = new { expression, awaitPromise = true, returnByValue = true }
        });
        await socket.SendAsync(request.AsMemory(), WebSocketMessageType.Text, true, ct);
        var buffer = new byte[65536];
        for (int i = 0; i < 16; i++)
        {
            int length = 0;
            ValueWebSocketReceiveResult part;
            do
            {
                if (length == buffer.Length) return failure;
                part = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
                if (part.MessageType != WebSocketMessageType.Text) return failure;
                if (part.Count == 0 && !part.EndOfMessage) return failure;
                length += part.Count;
            } while (!part.EndOfMessage);
            using var message = JsonDocument.Parse(buffer.AsMemory(0, length));
            var root = message.RootElement;
            if (!root.TryGetProperty("id", out var reply) ||
                reply.ValueKind != JsonValueKind.Number ||
                !reply.TryGetInt32(out var replyId) ||
                replyId != sequence) continue;
            if (root.TryGetProperty("error", out _) ||
                !root.TryGetProperty("result", out var result) ||
                result.TryGetProperty("exceptionDetails", out _) ||
                !result.TryGetProperty("result", out var inner) ||
                !inner.TryGetProperty("value", out var value))
                return failure;
            return map(value);
        }
        return failure;
    }

    public void Dispose()
    {
        _socket?.Dispose();
        _gate.Dispose();
    }
}
