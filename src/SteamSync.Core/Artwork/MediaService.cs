using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Utilities;

namespace SteamSync.Core.Artwork;

/// <summary>
/// Enrich detached library rows, then let the caller save the batch in one transaction.
/// Both operations use the same validated product mapping. Artwork never rewrites launch data.
/// </summary>
public sealed partial class MediaService : IDisposable
{
    private readonly MediaHttpClient _http;
    private readonly string _cacheRoot;
    private readonly SyncLogger _logger;
    private readonly SemaphoreSlim _imageSlots = new(2);
    private int _failures, _cacheWrites, _gridWrites, _variantsGenerated;

    public string Statistics => $"Store requests {_http.StoreRequests}, Grid API requests {_http.GridRequests}, " +
        $"downloads {Downloads} ({DownloadedBytes} bytes), variants {VariantsGenerated}, cache writes {CacheWrites}, " +
        $"grid writes {GridWrites}, failures {Failures}";

    public int Downloads => _http.Downloads;
    public long DownloadedBytes => _http.DownloadedBytes;
    public int Failures => _failures;
    public int CacheWrites => _cacheWrites;
    public int GridWrites => _gridWrites;
    public int VariantsGenerated => _variantsGenerated;

    public MediaService(string apiKey, string cacheRoot, SyncLogger logger, HttpMessageHandler? handler = null)
    {
        _cacheRoot = Path.GetFullPath(cacheRoot);
        _logger = logger;
        _http = new MediaHttpClient(apiKey, handler);
    }

    private static ParallelOptions Batch(CancellationToken ct) =>
        new() { MaxDegreeOfParallelism = 6, CancellationToken = ct };

    public Task EnrichAsync(IReadOnlyList<DetectedGame> games, CancellationToken ct = default) =>
        Parallel.ForEachAsync(games, Batch(ct), async (game, token) =>
        {
            if (game.ManualMatchId is > 0)
                game.NeedsMatchReview = false;

            if (game.ManualVR == null && VrDetectionUtility.HasLocalEvidence(game))
                game.AutoVR = true;

            game.IsVR = game.ManualVR ?? game.AutoVR ?? game.IsVR;
            if (game.RetryAfterUtc > DateTime.UtcNow) return;

            game.RetryAfterUtc = null;
            if (!game.StoreChecked && game.ManualVR == null && game.AutoVR == null)
            {
                try { await ResolveStoreAsync(game, token); }
                catch (Exception ex) when (IsProviderFailure(ex, token))
                {
                    Retry(game, "Steam Store", ex);
                }
            }

            if (_http.CanSearch && game.ManualMatchId == null && game.SteamGridDbId == null && !game.MatchChecked)
            {
                try
                {
                    var match = await ResolveGridAsync(game, token);
                    game.SteamGridDbId = match?.Id;
                    game.NeedsMatchReview = match == null;
                    game.MatchChecked = true;
                }
                catch (Exception ex) when (IsProviderFailure(ex, token))
                {
                    Retry(game, "SteamGridDB", ex);
                }
            }
        });

    private static string SourceName(DetectedGame game) =>
        string.IsNullOrWhiteSpace(game.SourceTitle) ? game.Title : game.SourceTitle;

    // Preserve edition, number and year tokens. A verified flag alone is insufficient to break a tie.
    // Strip apostrophes instead of splitting words (e.g. "Skydance's" == "Skydances").
    private static string Normalize(string title) =>
        Separators().Replace(
            title.Replace("™", "").Replace("®", "").Replace("©", "")
                 .Replace("'", "").Replace("’", ""),
            " ").Trim().ToUpperInvariant();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"(?:^|\s)((?:19|20)\d{2})$")]
    private static partial Regex TrailingYear();

    [GeneratedRegex(@"\s+VR$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingVr();

    private static IEnumerable<string> SearchTitles(string title)
    {
        yield return title;
        var stripped = TrailingVr().Replace(title, "").Trim();
        if (stripped.Length > 0 && stripped.Length < title.Length)
            yield return stripped;
    }

    // Only expand explicitly numbered installments. Bare numbers can be dates or part of the name.
    [GeneratedRegex(@"\b(Book|Part|Chapter)\s+([2-9])\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberedPart();

    private static readonly string[] Numerals = ["II", "III", "IV", "V", "VI", "VII", "VIII", "IX"];
    private static string RomanParts(string title) => NumberedPart().Replace(title,
        match => match.Groups[1].Value + " " + Numerals[match.Groups[2].Value[0] - '2']);

    private static IEnumerable<(string Query, string Expected)> GridQueries(string title)
    {
        foreach (var name in SearchTitles(title))
        {
            var expected = RomanParts(Normalize(name));
            yield return (name, expected);
            var alternate = RomanParts(name);
            if (alternate != name) yield return (alternate, expected);
            var year = TrailingYear().Match(expected);
            if (year.Success && year.Index > 0)
                yield return (expected[..year.Index], expected); // Still require matching release evidence.
        }
    }

    private sealed record Mapping([property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("data")] SteamGridDbGame? Data);

    private async Task<SteamGridDbGame?> ResolveGridAsync(DetectedGame game, CancellationToken ct)
    {
        if (game.OfficialSteamAppId is > 0)
        {
            try
            {
                var response = await _http.GetJsonAsync<Mapping>(
                    $"{MediaHttpClient.GridApi}/games/steam/{game.OfficialSteamAppId}", ct);
                if (response is { Success: true, Data.Id: > 0 }) return response.Data;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        }

        string title = SourceName(game);
        if (string.IsNullOrWhiteSpace(title)) return null;
        foreach (var (query, normalized) in GridQueries(title))
        {
            var year = TrailingYear().Match(normalized);
            var results = await SearchGridAsync(query, ct);
            var candidates = results.Where(g => g is { Id: > 0, Name.Length: > 0 } &&
                (RomanParts(Normalize(g.Name)) == normalized ||
                 year.Success && RomanParts(Normalize(g.Name)) == normalized[..year.Index] &&
                 g.ReleaseDate is >= -62135596800 and <= 253402300799 &&
                 DateTimeOffset.FromUnixTimeSeconds(g.ReleaseDate.Value).Year == int.Parse(year.Groups[1].Value)))
                .DistinctBy(g => g.Id).Take(2).ToList();
            if (candidates.Count == 1) return candidates[0];
            if (candidates.Count > 1) return null; // Never broaden past an ambiguous tie.
        }
        return null;
    }

    private async Task ResolveStoreAsync(DetectedGame game, CancellationToken ct)
    {
        const string api = "https://store.steampowered.com/api";
        var id = game.OfficialSteamAppId;
        if (id is null or 0)
        {
            var title = SourceName(game);
            if (string.IsNullOrWhiteSpace(title)) return;
            foreach (var candidate in SearchTitles(title))
            {
                var query = Uri.EscapeDataString(candidate);
                var results = await _http.GetJsonAsync<SteamStoreSearchResponse>($"{api}/storesearch/?term={query}&l=english&cc=US", ct);
                if (results.Items == null) throw new InvalidDataException("Missing Steam search results.");
                var normalized = Normalize(candidate);
                var valid = results.Items.Where(i => i is { Id: > 0, Name.Length: > 0 } && Normalize(i.Name) == normalized)
                    .Select(i => (uint)i.Id).Distinct().Take(2).ToList();
                if (valid.Count == 1) { id = valid[0]; break; }
                if (valid.Count > 1) { game.StoreChecked = true; return; }
            }
            if (id is null or 0)
            {
                game.StoreChecked = true;
                return;
            }
        }

        var details = await _http.GetJsonAsync<Dictionary<string, SteamStoreAppDetailsResponse>>(
            $"{api}/appdetails?appids={id}", ct);
        if (!details.TryGetValue(id.Value.ToString(), out var app) || app is not { Success: true, Data: not null })
            throw new InvalidDataException("Steam did not return valid app details.");

        if (app.Data.Type == "game")
        {
            game.OfficialSteamAppId = id;
            if (app.Data.Categories != null && !VrDetectionUtility.HasLocalEvidence(game))
            {
                game.AutoVR = app.Data.Categories.Any(c => c is { Id: 53 or 54 });
                game.IsVR = game.ManualVR ?? game.AutoVR.Value;
            }
        }
        game.StoreChecked = true;
    }

    private static bool IsProviderFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException
            or System.Text.Json.JsonException or OperationCanceledException or FormatException;

    private void Retry(DetectedGame game, string step, Exception ex)
    {
        game.RetryAfterUtc = DateTime.UtcNow.AddMinutes(5);
        RecordFailure(step, game.Title, ex);
    }

    private void RecordFailure(string step, string title, Exception ex)
    {
        if (Interlocked.Increment(ref _failures) <= 10)
            _logger.LogError(step, $"Could not process '{title}'", ex);
    }

    public void Dispose()
    {
        _http.Dispose();
        _imageSlots.Dispose();
    }
}
