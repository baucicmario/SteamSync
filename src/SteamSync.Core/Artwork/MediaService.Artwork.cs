using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SteamSync.Core.Models;

namespace SteamSync.Core.Artwork;

public sealed partial class MediaService
{
    internal bool ReplayOnly { get; set; }
    internal HashSet<uint>? RepaintAppIds { get; set; }
    internal Steam.SteamArtworkRefresh? LiveRefresh { get; set; }
    private const long MaxPixels = 16_000_000;
    private sealed record Asset(string Suffix, string Endpoint, string Query, string? SteamFallback);
    private static readonly Asset[] Assets =
    [
        new("p", "grids", "&dimensions=600x900", "library_600x900.jpg"),
        new("", "grids", "&dimensions=460x215,920x430", "header.jpg"),
        new("_hero", "heroes", "", "library_hero.jpg"),
        new("_logo", "logos", "", "logo.png"),
        new("_icon", "icons", "", null)
    ];

    public static void RefreshArtworkStatus(IReadOnlyList<DetectedGame> games, IReadOnlyList<string> gridDirectories)
    {
        GridInventory[] grids;
        try { grids = gridDirectories.Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new GridInventory(path)).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Inaccessible profiles cannot be counted as complete. Sync reports the failing path.
            grids = [];
        }
        foreach (var game in games)
            game.ArtworkCached = game.SteamAppId != 0 && grids.Length != 0 &&
                grids.All(grid => Assets.All(asset => grid.Contains(game.SteamAppId + asset.Suffix)));
    }

    public async Task SyncArtworkAsync(IReadOnlyList<DetectedGame> games, IReadOnlyList<string> gridDirectories,
        CancellationToken ct = default, IReadOnlyDictionary<uint, uint>? profileIds = null,
        IProgress<string>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        if (games.Count == 0) return;
        foreach (var game in games) game.ArtworkCached = false;
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var grids = new List<GridInventory>();
        bool accessible = true;
        foreach (var path in gridDirectories)
        {
            try
            {
                var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (directories.Add(canonical)) grids.Add(new GridInventory(canonical));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                accessible = false;
                RecordFailure("Grid", path, ex);
            }
        }
        if (grids.Count == 0) return;

        Directory.CreateDirectory(_cacheRoot);
        using var lease = File.Open(Path.Combine(_cacheRoot, "media.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string manifest = Path.Combine(_cacheRoot, "media-index.json");
        ArtworkIndex index;
        try { index = ArtworkIndex.Load(manifest); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            RecordFailure("Artwork index", manifest, ex);
            File.Move(manifest, manifest + "." + Guid.NewGuid().ToString("N") + ".invalid");
            index = new();
        }

        // Separate source products may intentionally share a provider match. Serialize only that asset.
        var gates = new ConcurrentDictionary<string, SemaphoreSlim>();
        int oldWrites = CacheWrites;
        int completed = 0;
        long nextUpdate = Environment.TickCount64 + 250;
        var progressLock = new object();
        try
        {
            await Parallel.ForEachAsync(games.GroupBy(game => profileIds?.GetValueOrDefault(game.SteamAppId) ?? game.SteamAppId), Batch(ct), async (group, token) =>
            {
                if (group.Key == 0 || group.Count() > 1)
                {
                    RecordFailure("Artwork", group.First().Title, new InvalidDataException("Missing or duplicate shortcut ID."));
                    return;
                }

                var game = group.First();
                var id = game.ManualMatchId ?? game.SteamGridDbId;
                bool complete = accessible;
                foreach (var asset in Assets)
                {
                    token.ThrowIfCancellationRequested();
                    string stem = group.Key + asset.Suffix;
                    if (id is null or <= 0)
                    {
                        complete &= grids.All(g => g.Contains(stem));
                        continue;
                    }

                    string key = GridKey(id.Value, asset);
                    string preferred = PreferredKey(game, asset, key, index);
                    string variant = VariantKey(preferred, game, asset, index);
                    // Legacy cache bytes have no provenance. Keep existing automatic output
                    // in place, but never trust those bytes for manual matches or previews.
                    string? legacy = game.ManualMatchId == null ? VariantKey($"sgdb-{id}{asset.Suffix}", game, asset) : null;
                    var targets = new List<(string Path, string? Hash)>();
                    foreach (var grid in grids)
                    {
                        try
                        {
                            if (LiveRefresh != null && grid.RecordedPath(stem) is { Length: > 0 } saved &&
                                index.Written.TryGetValue(saved, out var output) && output.Variant == variant &&
                                (ReplayOnly || output.LivePending || RepaintAppIds?.Contains(group.Key) == true))
                            {
                                var pending = await LiveRefresh.TryRefreshAsync(saved, group.Key, asset.Suffix,
                                    null, output.Hash, token);
                                index.Remember(saved, variant, output.Hash, pending);
                                continue;
                            }
                            if (ReplayOnly) continue;
                            var path = grid.GetTarget(stem, variant, index, legacy);
                            if (path == null) continue;
                            targets.Add((path, grid.Contains(stem) ? index.Written[path].Hash : null));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            RecordFailure("Artwork", stem, ex);
                            complete = false;
                        }
                    }
                    if (targets.Count == 0) continue;

                    var gate = gates.GetOrAdd(key, _ => new SemaphoreSlim(1));
                    await gate.WaitAsync(token);
                    byte[]? rendered;
                    string hash;
                    try
                    {
                        (rendered, variant) = await GetVariantAsync(game, asset, id.Value, key, index, token);
                        if (rendered == null)
                        {
                            complete = false;
                            continue;
                        }
                        // The cache read already verified these exact bytes, or SaveCache hashed them.
                        hash = index.Originals[CachePath(variant)];
                    }
                    catch (Exception ex) when (IsProviderFailure(ex, token) ||
                        ex is UnauthorizedAccessException or ImageFormatException or NotSupportedException)
                    {
                        if (!IsAuthenticationFailure(ex) && ex is not JsonException)
                            index.Defer(MissKey(game, key), DateTime.UtcNow.AddMinutes(5));
                        RecordFailure("Artwork", $"{game.Title} ({stem})", ex);
                        complete = false;
                        continue;
                    }
                    finally { gate.Release(); }

                    foreach (var target in targets)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (hash != target.Hash)
                            {
                                ArtworkIndex.Write(target.Path, rendered, target.Hash);
                                Interlocked.Increment(ref _gridWrites);
                            }
                            bool repaint = hash != target.Hash && LiveRefresh != null;
                            index.Remember(target.Path, variant, hash, repaint);
                            if (repaint && !await LiveRefresh!.TryRefreshAsync(target.Path, group.Key, asset.Suffix, rendered, hash, token))
                                index.Remember(target.Path, variant, hash);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            RecordFailure("Grid", target.Path, ex);
                            complete = false;
                        }
                    }
                }
                game.ArtworkCached = complete;
                if (progress != null)
                {
                    lock (progressLock)
                    {
                        completed++;
                        if (Environment.TickCount64 >= nextUpdate || completed == games.Count)
                        {
                            progress.Report($"Artwork checked for {completed} of {games.Count} games");
                            nextUpdate = Environment.TickCount64 + 250;
                        }
                    }
                }
            });
        }
        finally
        {
            foreach (var gate in gates.Values) gate.Dispose();
            if (CacheWrites != oldWrites || index.Changed)
            {
                ArtworkIndex.Write(manifest, JsonSerializer.SerializeToUtf8Bytes(index), cache: true);
                Interlocked.Increment(ref _cacheWrites);
            }
        }
    }

    private string VariantKey(string key, DetectedGame game, Asset asset, ArtworkIndex? index = null)
    {
        if (game.IsInstalled && !game.IsInstalling) return key;
        string badge = asset.Suffix == "p" && game.Platform is
            "GOG" or "EA" or "Epic" or "BattleNet" or "Rockstar" or "Ubisoft" or "Xbox" ? "-" + game.Platform : "";
        // A repaired original can have new pixels under the same provider ID.
        // Version the transformation independently of the provider lookup.
        var source = index == null ? "" : "-v1-" + index.Originals.GetValueOrDefault(CachePath(key));
        return key + source + (game.IsInstalling ? "-installing" : "-uninstalled") + badge;
    }

    internal static void RetryManualArtwork(string cacheRoot, int id)
    {
        string manifest = Path.Combine(cacheRoot, "media-index.json");
        if (!File.Exists(manifest)) return;
        using var lease = File.Open(Path.Combine(cacheRoot, "media.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var index = ArtworkIndex.Load(manifest);
        foreach (var asset in Assets) index.ClearMissing("manual-" + GridKey(id, asset));
        if (index.Changed) ArtworkIndex.Write(manifest, JsonSerializer.SerializeToUtf8Bytes(index), cache: true);
    }

    private static string GridKey(int id, Asset asset) => $"sgdb-v2-{id}{asset.Suffix}";
    private static string MissKey(DetectedGame game, string key) => game.ManualMatchId != null ? "manual-" + key :
        game.OfficialSteamAppId is > 0 ? $"auto-{game.OfficialSteamAppId}-{key}" : key;
    private static string? SteamKey(DetectedGame game, Asset asset, string key) =>
        game.ManualMatchId == null && asset.SteamFallback != null && game.OfficialSteamAppId is > 0
            ? $"steam-{game.OfficialSteamAppId}-{key}" : null;
    private string CachePath(string key) => Path.Combine(_cacheRoot, key + ".png");

    private string PreferredKey(DetectedGame game, Asset asset, string key, ArtworkIndex index)
    {
        var fallback = SteamKey(game, asset, key);
        return fallback != null && !index.Originals.ContainsKey(CachePath(key)) && index.Originals.ContainsKey(CachePath(fallback))
            ? fallback : key;
    }

    private async Task<(byte[]? Bytes, string Variant)> GetVariantAsync(DetectedGame game, Asset asset, int id, string gridKey,
        ArtworkIndex index, CancellationToken ct)
    {
        string key = PreferredKey(game, asset, gridKey, index);
        string miss = MissKey(game, gridKey);
        string variant = VariantKey(key, game, asset, index);
        if (ReadCached(CachePath(variant), index) is { } ready) return (ready, variant);
        var original = key == variant ? null : ReadCached(CachePath(key), index);
        bool downloaded = original == null;
        ImageInfo? candidateInfo = null;
        if (original == null)
        {
            if (!_http.CanSearch || index.MissingUntil.GetValueOrDefault(miss) > DateTime.UtcNow) return (null, variant);
            (original, key, candidateInfo) = await GetOriginalAsync(game, asset, id, gridKey, ct);
            miss = MissKey(game, gridKey); // Lazy Store resolution can change the fallback identity.
            if (original == null)
            {
                index.Defer(miss, asset.SteamFallback != null && !game.StoreChecked && game.RetryAfterUtc > DateTime.UtcNow
                    ? game.RetryAfterUtc.Value : DateTime.UtcNow.AddDays(1));
                return (null, variant);
            }
        }

        string source = CachePath(key);
        await _imageSlots.WaitAsync(ct);
        try
        {
            var info = candidateInfo ?? Image.Identify(original);
            if ((long)info.Width * info.Height > MaxPixels)
                throw new InvalidDataException("Artwork exceeds the supported pixel limit.");
            using var image = Image.Load<Rgba32>(new SixLabors.ImageSharp.Formats.DecoderOptions { MaxFrames = 1 }, original);
            if (downloaded)
            {
                var png = info.Metadata.DecodedImageFormat?.Name == "PNG" && info.FrameMetadataCollection.Count == 1
                    ? original : Encode(image);
                SaveCache(source, png, index);
                index.ClearMissing(miss);
                variant = VariantKey(key, game, asset, index);
                if (key == variant) return (png, variant);
                if (ReadCached(CachePath(variant), index) is { } cached) return (cached, variant);
            }

            image.Mutate(x => x.Grayscale());
            if (asset.Suffix == "p" && variant.EndsWith("-" + game.Platform, StringComparison.Ordinal))
                DrawLogo(image, game.Platform);
            if (game.IsInstalling) DrawInstallingIndicator(image);
            ct.ThrowIfCancellationRequested();
            var bytes = Encode(image);
            ct.ThrowIfCancellationRequested();
            SaveCache(CachePath(variant), bytes, index);
            Interlocked.Increment(ref _variantsGenerated);
            return (bytes, variant);
        }
        finally { _imageSlots.Release(); }
    }

    private static byte[]? ReadCached(string path, ArtworkIndex index)
    {
        if (!index.Originals.TryGetValue(path, out var hash)) return null;
        if (File.Exists(path))
        {
            byte[] data = File.ReadAllBytes(path);
            if (Convert.ToHexString(SHA256.HashData(data)) == hash) return data;
        }
        index.ForgetOriginal(path);
        return null;
    }

    private void SaveCache(string path, byte[] png, ArtworkIndex index)
    {
        ArtworkIndex.Write(path, png, cache: true);
        index.Originals[path] = Convert.ToHexString(SHA256.HashData(png));
        Interlocked.Increment(ref _cacheWrites);
    }

    private static byte[] Encode(Image<Rgba32> image)
    {
        using var output = new MemoryStream();
        // Preserve the full RGBA image. Spend less CPU searching for smaller lossless blocks.
        image.SaveAsPng(output, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed });
        return output.ToArray();
    }

    private static void DrawLogo(Image<Rgba32> image, string platform)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Logos", platform + ".png");
        if (!File.Exists(path) || image.Width < 30 || image.Height < 30) return;
        using var logo = Image.Load<Rgba32>(path);
        int size = Math.Min(image.Width / 3, image.Height / 8);
        logo.Mutate(x => x.Resize(new ResizeOptions { Size = new Size(size, size), Mode = ResizeMode.Max }));
        int padding = Math.Max(2, image.Width / 50);
        image.Mutate(x => x.DrawImage(logo, new Point(padding, padding), 1f));
    }

    private static void DrawInstallingIndicator(Image<Rgba32> image)
    {
        // A striped band denotes activity, never a made-up percentage of progress.
        image.ProcessPixelRows(rows =>
        {
            for (int y = image.Height - Math.Max(1, image.Height / 20); y < image.Height; y++)
            {
                var row = rows.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                    row[x] = ((x + y) / 12) % 2 == 0 ? new Rgba32(42, 166, 255) : new Rgba32(25, 92, 161);
            }
        });
    }

    private async Task<List<SteamGridDbImage>> ImageCandidatesAsync(Asset asset, int id, CancellationToken ct)
    {
        string mimes = asset.Endpoint is "icons" or "logos" ? "image/png" : "image/png,image/jpeg";
        var url = $"{MediaHttpClient.GridApi}/{asset.Endpoint}/game/{id}?mimes={mimes}&types=static{asset.Query}";
        var response = await _http.GetJsonAsync<SteamGridDbImageResponse>(url, ct);
        if (!response.Success || response.Data == null) throw new InvalidDataException("Invalid image list.");
        return response.Data
            .Where(item => item is { Nsfw: false, Humor: false, Url.Length: > 0 } &&
                (item.Width <= 0 || item.Height <= 0 || (long)item.Width * item.Height <= MaxPixels))
            .OrderByDescending(i => i.Score)
            .Take(3)
            .ToList();
    }

    private async Task<(byte[]? Bytes, string Key, ImageInfo? Info)> GetOriginalAsync(DetectedGame game, Asset asset, int id,
        string gridKey, CancellationToken ct)
    {
        var candidates = await ImageCandidatesAsync(asset, id, ct);
        foreach (var candidate in candidates)
        {
            try
            {
                var bytes = await _http.DownloadAsync(candidate.Url, ct);
                var info = Image.Identify(bytes);
                if ((long)info.Width * info.Height <= MaxPixels) return (bytes, gridKey, info);
            }
            catch (Exception ex) when (ex is ImageFormatException or NotSupportedException or InvalidDataException
                or HttpRequestException { StatusCode: HttpStatusCode.NotFound })
            {
                // Try the next highest-scoring candidate before failing the asset.
            }
        }

        // A manual correction invalidates any automatic cross-provider fallback for this asset.
        if (asset.SteamFallback != null && game.ManualMatchId == null && !game.StoreChecked && game.OfficialSteamAppId is null or 0)
        {
            if (game.RetryAfterUtc > DateTime.UtcNow) return (null, gridKey, null);
            try { await ResolveStoreAsync(game, ct); }
            catch (Exception ex) when (IsProviderFailure(ex, ct))
            {
                DeferStore(game, ex);
                throw;
            }
        }
        var steamKey = SteamKey(game, asset, gridKey);
        if (steamKey == null && candidates.Count != 0) throw new InvalidDataException("No usable artwork candidate.");
        if (steamKey == null) return (null, gridKey, null);
        try
        {
            return (await _http.DownloadAsync(
                $"https://cdn.akamai.steamstatic.com/steam/apps/{game.OfficialSteamAppId}/{asset.SteamFallback}", ct), steamKey, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return (null, gridKey, null); }
    }
}
