using System.Net;
using System.Text;
using System.Text.Json;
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

    public Task EnrichAsync(IReadOnlyList<DetectedGame> games, CancellationToken ct = default,
        bool retryUnmatched = false, bool requireStoreId = false) =>
        Parallel.ForEachAsync(games, Batch(ct), async (game, token) =>
        {
            if (game.ManualMatchId is > 0)
                game.NeedsMatchReview = false;

            bool local = VrDetectionUtility.Refresh(game);

            // Only Store retries use the persisted timer. Grid backoff follows its API key.
            if (game.StoreChecked || game.RetryAfterUtc <= DateTime.UtcNow) game.RetryAfterUtc = null;
            bool needsIdentity = _http.CanSearch && game.ManualMatchId == null;
            if (!game.StoreChecked && game.RetryAfterUtc == null &&
                (requireStoreId || needsIdentity || game.OfficialSteamAppId is > 0 || !local && game.ManualVR == null))
            {
                try { await ResolveStoreAsync(game, token); }
                catch (Exception ex) when (IsProviderFailure(ex, token))
                {
                    DeferStore(game, ex);
                    RecordFailure("Steam Store", game.Title, ex);
                }
            }

            if (_http.CanSearch && game.ManualMatchId == null && game.SteamGridDbId == null &&
                (!game.MatchChecked || retryUnmatched && game.NeedsMatchReview))
            {
                try
                {
                    var (id, needsReview) = await ResolveGridAsync(game, token);
                    game.SteamGridDbId = id;
                    game.NeedsMatchReview |= needsReview;
                    game.MatchChecked = id.HasValue || game.StoreChecked;
                }
                catch (Exception ex) when (IsProviderFailure(ex, token))
                {
                    RecordFailure("SteamGridDB", game.Title, ex);
                }
            }
        });

    private static string SourceName(DetectedGame game) =>
        string.IsNullOrWhiteSpace(game.SourceTitle) ? game.Title : game.SourceTitle;

    // Preserve edition, number and year tokens. A verified flag alone is insufficient to break a tie.
    // Strip apostrophes instead of splitting words (e.g. "Skydance's" == "Skydances").
    private static string Normalize(string title)
    {
        var plain = Accents().Replace(title.Normalize(NormalizationForm.FormD), "")
            .Replace("™", "").Replace("®", "").Replace("©", "")
            .Replace("'", "").Replace("’", "").Replace("&", " and ");
        return RomanParts(Separators().Replace(plain, " ").Trim().ToUpperInvariant());
    }

    [GeneratedRegex(@"\p{Mn}+")]
    private static partial Regex Accents();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"(?:^|\s)((?:19|20)[0-9]{2})$")]
    private static partial Regex TrailingYear();

    private static Match ReleaseYear(string title)
    {
        var year = TrailingYear().Match(title);
        return year.Success && year.Index > 0 && int.Parse(year.Groups[1].Value) <= DateTime.UtcNow.Year + 1
            ? year : Match.Empty;
    }

    [GeneratedRegex(@"\s+VR$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingVr();

    private static IEnumerable<string> SearchTitles(string title)
    {
        yield return title;
        var stripped = TrailingVr().Replace(title, "").Trim();
        if (stripped.Length > 0 && stripped.Length < title.Length)
            yield return stripped;
    }

    // Keep numbers inside titles intact unless explicitly labelled as installments.
    [GeneratedRegex(@"\b(?:(Book|Part|Chapter)\s+|(?<=\S\s)(?=\w+$))([2-9]|1[0-9]|20|[IVX]+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberedPart();

    private static readonly string[] Numerals =
        ["II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI", "XII", "XIII", "XIV", "XV", "XVI", "XVII", "XVIII", "XIX", "XX"];

    private static string RomanParts(string title, bool reverse = false) => NumberedPart().Replace(title, match =>
    {
        string prefix = match.Groups[1].Success ? match.Groups[1].Value + " " : "";
        var token = match.Groups[2].Value;
        if (int.TryParse(token, out var number)) return prefix + Numerals[number - 2];
        int index = Array.IndexOf(Numerals, token.ToUpperInvariant());
        return reverse && index >= 0 ? prefix + (index + 2) : match.Value;
    });

    private static IEnumerable<(string Query, string Expected)> GridQueries(string title)
    {
        foreach (var name in SearchTitles(title))
        {
            var expected = Normalize(name);
            yield return (name, expected);
            var alternate = RomanParts(name, reverse: true);
            if (alternate != name) yield return (alternate, expected);
            var year = ReleaseYear(expected);
            if (year.Success)
                yield return (expected[..year.Index], expected); // Still require matching release evidence.
        }
    }

    private sealed record Mapping([property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("data")] SteamGridDbGame? Data);

    private async Task<(int? Id, bool NeedsReview)> ResolveGridAsync(DetectedGame game, CancellationToken ct)
    {
        if (game.OfficialSteamAppId is > 0)
        {
            try
            {
                var response = await _http.GetJsonAsync<Mapping>(
                    $"{MediaHttpClient.GridApi}/games/steam/{game.OfficialSteamAppId}", ct);
                if (response is { Success: true, Data.Id: > 0 }) return (response.Data.Id, false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        }

        string title = SourceName(game);
        if (string.IsNullOrWhiteSpace(title)) return (null, true);
        int? firstSuggestion = null;
        foreach (var (query, normalized) in GridQueries(title))
        {
            var year = ReleaseYear(normalized);
            var results = (await SearchGridAsync(query, ct)).Where(IsGridCandidate).ToList();
            firstSuggestion ??= results.FirstOrDefault()?.Id;
            var candidates = results.Where(g => Normalize(g.Name) == normalized ||
                 year.Success && Normalize(g.Name) == normalized[..year.Index] &&
                 g.ReleaseDate is >= -62135596800 and <= 253402300799 &&
                 DateTimeOffset.FromUnixTimeSeconds(g.ReleaseDate.Value).Year == int.Parse(year.Groups[1].Value))
                .DistinctBy(g => g.Id).Take(2).ToList();
            if (candidates.Count > 0) return (candidates[0].Id, candidates.Count > 1);
        }
        // Use provider order only after all more specific lookups have failed.
        return (firstSuggestion, true);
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
        if (!details.TryGetValue(id.Value.ToString(), out var app) || app == null || app.Success && app.Data == null)
            throw new InvalidDataException("Steam did not return valid app details.");

        if (!app.Success)
            _logger.Log("Steam Store", $"No details for AppID {id}. Check the saved ID if this is unexpected.");
        else if (app.Data!.Type is "game" or "demo" or "mod")
        {
            game.OfficialSteamAppId = id;
            game.AutoVR = app.Data.Categories?.Any(c => c is { Id: 53 or 54 });
        }
        game.StoreChecked = true;
        VrDetectionUtility.Refresh(game);
        game.RetryAfterUtc = null;
    }

    private static bool IsProviderFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException
            or System.Text.Json.JsonException or OperationCanceledException or FormatException;

    private static bool IsAuthenticationFailure(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };

    private static void DeferStore(DetectedGame game, Exception ex)
    {
        if (!IsAuthenticationFailure(ex) && ex is not JsonException)
            game.RetryAfterUtc = DateTime.UtcNow.AddMinutes(5);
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
