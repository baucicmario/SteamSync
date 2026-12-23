using System.Net;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using SteamSync.Core.Models;

namespace SteamSync.Core.Artwork;

public sealed record MatchCandidate(int Id, string Name, int? Year, string Evidence);

public sealed partial class MediaService
{
    private async Task<List<SteamGridDbGame>> SearchGridAsync(string query, CancellationToken ct)
    {
        var search = await _http.GetJsonAsync<SteamGridDbSearchResponse>(
            $"{MediaHttpClient.GridApi}/search/autocomplete/{Uri.EscapeDataString(query)}", ct);
        if (!search.Success || search.Data == null) throw new InvalidDataException("Invalid match response.");
        return search.Data;
    }

    // Only the explicit query leaves the machine. Source titles and local file evidence stay local.
    public async Task<IReadOnlyList<MatchCandidate>> SearchMatchesAsync(string query, string sourceTitle, CancellationToken ct)
    {
        query = query.Trim();
        if (query.Length == 0) return [];
        if (!_http.CanSearch) throw new InvalidOperationException("Add a SteamGridDB API key in Settings to search.");
        List<SteamGridDbGame> results;
        if (query.StartsWith('#'))
        {
            if (!int.TryParse(query.AsSpan(1), out var id) || id <= 0)
                throw new FormatException("Enter a positive SteamGridDB ID after #.");
            try
            {
                var response = await _http.GetJsonAsync<Mapping>($"{MediaHttpClient.GridApi}/games/id/{id}", ct);
                results = response.Success && response.Data?.Id == id ? [response.Data] : [];
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return []; }
        }
        else results = await SearchGridAsync(query, ct);

        var source = RomanParts(Normalize(sourceTitle));
        var year = TrailingYear().Match(source);
        return results.Where(g => g is { Id: > 0, Name.Length: > 0 }).DistinctBy(g => g.Id).Select(g =>
        {
            int? released = g.ReleaseDate is >= -62135596800 and <= 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds(g.ReleaseDate.Value).Year : null;
            var name = RomanParts(Normalize(g.Name));
            var evidence = name == source ? "Same title" :
                year.Success && name == source[..year.Index] ? "Same base title" : "Different title";
            if (year.Success && released.HasValue)
                evidence += released == int.Parse(year.Groups[1].Value) ? " · Year matches" : " · Check year";
            if (g.Verified) evidence += " · Verified listing";
            return new MatchCandidate(g.Id, g.Name, released, evidence);
        }).ToArray();
    }

    // Previewing a result never writes an ownership record or changes a Steam grid.
    public async Task<byte[]?> GetCoverPreviewAsync(int id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        string path = Path.Combine(_cacheRoot, $"sgdb-{id}p.png");
        if (File.Exists(path))
        {
            var index = ArtworkIndex.Load(Path.Combine(_cacheRoot, "media-index.json"));
            if (ReadCached(path, index) is { } cached) return Preview(cached);
        }
        if (!_http.CanSearch) return null;
        var portrait = Assets.Single(a => a.Suffix == "p");
        foreach (var candidate in await ImageCandidatesAsync(portrait, id, ct))
        {
            var url = string.IsNullOrWhiteSpace(candidate.Thumb) ? candidate.Url : candidate.Thumb;
            try { return Preview(await _http.DownloadAsync(url, ct)); }
            catch (Exception ex) when (ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound }
                or ImageFormatException or InvalidDataException or NotSupportedException) { }
        }
        return null;
    }

    private static byte[] Preview(byte[] bytes)
    {
        var info = Image.Identify(bytes);
        if ((long)info.Width * info.Height > MaxPixels) throw new InvalidDataException("Cover exceeds the pixel limit.");
        using var image = Image.Load(new SixLabors.ImageSharp.Formats.DecoderOptions { MaxFrames = 1 }, bytes);
        image.Mutate(x => x.Resize(new ResizeOptions { Size = new Size(480, 720), Mode = ResizeMode.Max }));
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }
}
