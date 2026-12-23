using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SteamSync.Core.Models;

namespace SteamSync.Core.Artwork;

public sealed partial class MediaService
{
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Inaccessible profiles cannot be counted as complete. Sync reports the failing path.
            grids = [];
        }
        foreach (var game in games)
            game.ArtworkCached = game.SteamAppId != 0 && grids.Length != 0 &&
                grids.All(grid => Assets.All(asset => grid.Contains(game.SteamAppId + asset.Suffix)));
    }

    public async Task SyncArtworkAsync(IReadOnlyList<DetectedGame> games, IReadOnlyList<string> gridDirectories,
        CancellationToken ct = default, IReadOnlyDictionary<uint, uint>? profileIds = null)
    {
        ct.ThrowIfCancellationRequested();
        if (gridDirectories.Count == 0 || games.Count == 0) return;
        var grids = new List<GridInventory>();
        foreach (var path in gridDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { grids.Add(new GridInventory(path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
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
        try
        {
            await Parallel.ForEachAsync(games.GroupBy(game => profileIds?[game.SteamAppId] ?? game.SteamAppId), Batch(ct), async (group, token) =>
            {
                if (group.Key == 0 || group.Count() > 1)
                {
                    RecordFailure("Artwork", group.First().Title, new InvalidDataException("Missing or duplicate shortcut ID."));
                    return;
                }

                var game = group.First();
                var id = game.ManualMatchId ?? game.SteamGridDbId;
                bool complete = grids.Count == gridDirectories.Count;
                foreach (var asset in Assets)
                {
                    token.ThrowIfCancellationRequested();
                    string stem = group.Key + asset.Suffix;
                    if (id is null or <= 0)
                    {
                        complete &= grids.All(g => g.Contains(stem));
                        continue;
                    }

                    string key = $"sgdb-{id}{asset.Suffix}";
                    string variant = VariantKey(key, game, asset);
                    var targets = new List<(string Path, string? Hash)>();
                    foreach (var grid in grids)
                    {
                        try
                        {
                            var path = grid.GetTarget(stem, variant, index);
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
                    try
                    {
                        rendered = await GetVariantAsync(game, asset, id.Value, key, variant, index, token);
                    }
                    catch (Exception ex) when (IsProviderFailure(ex, token) ||
                        ex is UnauthorizedAccessException or ImageFormatException or NotSupportedException)
                    {
                        index.Defer(key, DateTime.UtcNow.AddMinutes(5));
                        RecordFailure("Artwork", $"{game.Title} ({stem})", ex);
                        complete = false;
                        continue;
                    }
                    finally { gate.Release(); }

                    if (rendered == null)
                    {
                        complete = false;
                        continue;
                    }

                    string hash = Convert.ToHexString(SHA256.HashData(rendered));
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

    private static string VariantKey(string key, DetectedGame game, Asset asset)
    {
        if (game.IsInstalled && !game.IsInstalling) return key;
        string badge = asset.Suffix == "p" && game.Platform is
            "GOG" or "EA" or "Epic" or "BattleNet" or "Rockstar" or "Ubisoft" or "Xbox" ? "-" + game.Platform : "";
        return key + (game.IsInstalling ? "-installing" : "-uninstalled") + badge;
    }

    private async Task<byte[]?> GetVariantAsync(DetectedGame game, Asset asset, int id, string key, string variant,
        ArtworkIndex index, CancellationToken ct)
    {
        // Cache keys contain only numeric provider IDs, fixed asset names and known platform names.
        string source = Path.Combine(_cacheRoot, key + ".png");
        string output = Path.Combine(_cacheRoot, variant + ".png");
        if (ReadCached(output, index) is { } ready) return ready;
        var original = source == output ? null : ReadCached(source, index);
        if (original == null)
        {
            if (!_http.CanSearch || index.MissingUntil.GetValueOrDefault(key) > DateTime.UtcNow) return null;
            original = await GetOriginalAsync(game, asset, id, ct);
            if (original == null)
            {
                index.Defer(key, asset.SteamFallback != null && !game.StoreChecked && game.RetryAfterUtc > DateTime.UtcNow
                    ? game.RetryAfterUtc.Value : DateTime.UtcNow.AddDays(1));
                return null;
            }
        }

        await _imageSlots.WaitAsync(ct);
        try
        {
            var info = Image.Identify(original);
            if ((long)info.Width * info.Height > MaxPixels)
                throw new InvalidDataException("Artwork exceeds the supported pixel limit.");
            using var image = Image.Load<Rgba32>(new SixLabors.ImageSharp.Formats.DecoderOptions { MaxFrames = 1 }, original);
            if (!index.Originals.ContainsKey(source))
            {
                var png = info.Metadata.DecodedImageFormat?.Name == "PNG" && info.FrameMetadataCollection.Count == 1
                    ? original : Encode(image);
                SaveCache(source, png, index);
                index.MissingUntil.TryRemove(key, out _);
                if (source == output) return png;
            }
            if (output == source) return original;

            image.Mutate(x => x.Grayscale());
            if (asset.Suffix == "p" && variant.EndsWith("-" + game.Platform, StringComparison.Ordinal))
                DrawLogo(image, game.Platform);
            if (game.IsInstalling) DrawInstallingIndicator(image);
            ct.ThrowIfCancellationRequested();
            var bytes = Encode(image);
            SaveCache(output, bytes, index);
            Interlocked.Increment(ref _variantsGenerated);
            return bytes;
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
        index.Originals.TryRemove(path, out _);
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
        image.SaveAsPng(output);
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

    private async Task<byte[]?> GetOriginalAsync(DetectedGame game, Asset asset, int id, CancellationToken ct)
    {
        var candidates = await ImageCandidatesAsync(asset, id, ct);
        foreach (var candidate in candidates)
        {
            try
            {
                var bytes = await _http.DownloadAsync(candidate.Url, ct);
                if (candidates.Count == 1) return bytes;
                var info = Image.Identify(bytes);
                if ((long)info.Width * info.Height <= MaxPixels) return bytes;
            }
            catch (Exception ex) when (ex is ImageFormatException or NotSupportedException or InvalidDataException
                or HttpRequestException { StatusCode: HttpStatusCode.NotFound })
            {
                // Try the next highest-scoring candidate before failing the asset.
            }
        }

        // A manual correction invalidates any automatic cross-provider fallback for this asset.
        if (asset.SteamFallback == null || game.ManualMatchId != null) return null;
        if (!game.StoreChecked && game.OfficialSteamAppId == null)
        {
            if (game.RetryAfterUtc > DateTime.UtcNow) return null;
            try { await ResolveStoreAsync(game, ct); }
            catch (Exception ex) when (IsProviderFailure(ex, ct))
            {
                game.RetryAfterUtc = DateTime.UtcNow.AddMinutes(5);
                throw;
            }
        }
        if (game.OfficialSteamAppId is not > 0) return null;
        try
        {
            return await _http.DownloadAsync(
                $"https://cdn.akamai.steamstatic.com/steam/apps/{game.OfficialSteamAppId}/{asset.SteamFallback}", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }
}
