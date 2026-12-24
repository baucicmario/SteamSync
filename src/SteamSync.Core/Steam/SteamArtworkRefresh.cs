using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Win32;
using SteamSync.Core.Artwork;
using SteamSync.Core.Logging;

namespace SteamSync.Core.Steam;

// Optional repaint after the normal atomic grid write. No debugger activation,
// arbitrary endpoints, commands, login data or executable paths cross this boundary.
internal sealed class SteamArtworkRefresh(SyncLogger log, Func<string?>? activeProfile = null,
    Func<uint, int, byte[], CancellationToken, Task<bool>>? apply = null) : IDisposable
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
    private readonly ClientWebSocket _socket = new();
    private bool _failed;
    private int _sequence;
    public int Accepted { get; private set; }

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
            string? Account() => activeProfile == null ? ActiveProfile() : activeProfile();
            if (string.IsNullOrEmpty(profile) || profile != Account()) return false;
            if (_failed) { Pending++; return true; }
            if ((png?.LongLength ?? new FileInfo(path).Length) > 8 * 1024 * 1024) return false;
            if (png == null)
            {
                png = await File.ReadAllBytesAsync(path, ct);
                if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)) != hash) return false;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            if (apply == null && _socket.State == WebSocketState.None)
                await ConnectAsync(timeout.Token);
            if (profile != Account() || !ArtworkIndex.SameContent(path, hash)) return false;
            var ok = apply == null ? await SendArtworkAsync(_socket, ++_sequence, id, slot, png, timeout.Token)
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

    private async Task ConnectAsync(CancellationToken ct)
    {
        using var version = JsonDocument.Parse(await Discovery.GetByteArrayAsync("json/version", ct));
        if (!version.RootElement.TryGetProperty("User-Agent", out var agent) ||
            agent.GetString()?.Contains("Valve Steam Client", StringComparison.Ordinal) != true)
            throw new InvalidDataException();
        using var pages = JsonDocument.Parse(await Discovery.GetByteArrayAsync("json", ct));
        var target = Target(version.RootElement, pages.RootElement) ?? throw new InvalidDataException();
        await _socket.ConnectAsync(target, LocalSocket, ct);
    }

    internal static async Task<bool> SendArtworkAsync(WebSocket socket, int sequence, uint id, int slot,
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
                if (length == buffer.Length) return false;
                part = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
                if (part.MessageType != WebSocketMessageType.Text) return false;
                length += part.Count;
            } while (!part.EndOfMessage);
            using var message = JsonDocument.Parse(buffer.AsMemory(0, length));
            var root = message.RootElement;
            if (!root.TryGetProperty("id", out var reply) || reply.GetInt32() != sequence) continue;
            return root.TryGetProperty("result", out var result) && !result.TryGetProperty("exceptionDetails", out _) &&
                result.GetProperty("result").GetProperty("value").ValueKind == JsonValueKind.True;
        }
        return false;
    }

    public void Dispose()
    {
        _socket.Dispose();
        _gate.Dispose();
    }
}
