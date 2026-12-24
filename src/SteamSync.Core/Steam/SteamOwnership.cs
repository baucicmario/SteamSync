using System.Text.Json;
using SteamSync.Core.Models;
using SteamSync.Core.Utilities;

namespace SteamSync.Core.Steam;

/// <summary>Profile-specific positive ownership evidence. Installation and play history alone aren't licenses.</summary>
public sealed class SteamOwnership
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 32 * 1024 * 1024
    };
    private readonly HttpClient _client;
    private readonly string? _key;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    internal const string KeyVariable = "STEAMSYNC_STEAM_WEB_API_KEY";
    internal readonly record struct Snapshot(Library? Owned, DateTimeOffset Retry, DateTimeOffset Expires,
        bool Stale = false);
    private readonly Dictionary<uint, Snapshot> _cache = [];

    public SteamOwnership() : this(Client, Environment.GetEnvironmentVariable(KeyVariable)) { }

    internal SteamOwnership(HttpClient client, string? key, TimeProvider? clock = null)
    {
        _client = client;
        _key = key?.Trim();
        _clock = clock ?? TimeProvider.System;
    }

    public bool Enabled => !string.IsNullOrEmpty(_key);

    internal sealed class Library
    {
        private readonly Dictionary<uint, string> _titles = [];

        public bool Contains(DetectedGame game)
        {
            // Store search can fall back to a base title. Require independent confirmation
            // from the original launcher title before suppressing an edition or remaster.
            if (game.OfficialSteamAppId is not uint id || !_titles.TryGetValue(id, out var title)) return false;
            string source = string.IsNullOrWhiteSpace(game.SourceTitle) && !game.ManualTitle ? game.Title : game.SourceTitle;
            return title.Length != 0 && title == GamePrioritizer.GetDuplicateKey(source);
        }

        public static Library? Parse(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("response", out var response) ||
                response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("game_count", out var count) ||
                count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int expected)) return null;
            var library = new Library();
            if (!response.TryGetProperty("games", out var games)) return expected == 0 ? library : null;
            if (games.ValueKind != JsonValueKind.Array || games.GetArrayLength() != expected) return null;
            foreach (var item in games.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("appid", out var app) ||
                    app.ValueKind != JsonValueKind.Number || !app.TryGetUInt32(out uint id) || id == 0 ||
                    !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                    !library._titles.TryAdd(id, GamePrioritizer.GetDuplicateKey(name.GetString()))) return null;
            }
            return library;
        }
    }

    internal async Task<Snapshot> ReadAsync(string profile, CancellationToken token)
    {
        if (!Enabled || !_key!.All(char.IsAsciiHexDigit) ||
            !uint.TryParse(profile, out uint account) || account == 0 || profile != account.ToString()) return default;

        await _gate.WaitAsync(token);
        try
        {
            if (_cache.TryGetValue(account, out var cached) && cached.Retry > _clock.GetUtcNow()) return cached;
            Library? library = null;
            bool transient = false;
            try
            {
                const ulong individualPublic = 76561197960265728UL;
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/?steamid={individualPublic + account}&include_appinfo=1");
                request.Headers.Add("x-webapi-key", _key);
                using var response = await _client.SendAsync(request, token);
                transient = (int)response.StatusCode is 408 or 429 or >= 500;
                if (response.IsSuccessStatusCode)
                {
                    using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                    library = Library.Parse(data.RootElement);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException)
            {
                // Caller reports a per-profile warning without potentially sensitive HTTP details.
                transient = true;
            }
            token.ThrowIfCancellationRequested();
            var now = _clock.GetUtcNow();
            if (library != null)
                return _cache[account] = new(library, now.AddMinutes(15), now.AddHours(1));
            var retry = now.AddMinutes(1);
            if (transient && cached.Owned != null && cached.Expires > now)
                return _cache[account] = cached with
                {
                    Retry = retry < cached.Expires ? retry : cached.Expires,
                    Stale = true
                };
            return _cache[account] = new(null, retry, now);
        }
        finally { _gate.Release(); }
    }
}
