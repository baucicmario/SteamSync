using SteamSync.Core.Artwork;
using SteamSync.Core.Data;
using SteamSync.Core.Detection;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Steam;

namespace SteamSync.Core;

/// <summary>One desktop operation. Call on a worker, with no bound UI objects or open DB transaction during HTTP.</summary>
public sealed class LibraryWorkflow(string directory, SyncLogger logger, HttpMessageHandler? handler = null,
    ISteamProcess? process = null, SteamOwnership? ownership = null)
{
    private readonly SteamOwnership? _ownership = ownership ??
        (handler == null && process == null ? new SteamOwnership() : null);

    public int LiveArtworkPending { get; private set; }
    public int LiveArtworkAccepted { get; private set; }

    public bool IsSteamRunning(AppSettings settings)
    {
        if (process != null) return process.IsRunning();
        var root = settings.SteamInstallPath ?? SteamPathResolver.GetSteamInstallPath()
            ?? throw new InvalidOperationException("Steam installation not found.");
        return new SteamProcessManager(root).IsRunning();
    }

    public IReadOnlyCollection<string> CompletedSources { get; private set; } = [];

    public int CacheWrites { get; private set; }
    public int GridWrites { get; private set; }
    public int VariantsGenerated { get; private set; }
    public int MediaRowsSaved { get; private set; }

    private string Database => Path.Combine(directory, "steamsync.db");
    private string Cache => Path.Combine(directory, "Cache");
    public SteamSyncDbContext OpenDatabase() => new(Database);

    public List<DetectedGame> Load()
    {
        using var db = OpenDatabase();
        return new GameRepository(db).GetAll();
    }

    public async Task<List<DetectedGame>> DiscoverAsync(AppSettings settings, bool fullRescan,
        IProgress<(string, int)>? progress, CancellationToken ct, GameDetectionService? detection = null)
    {
        if (detection == null)
        {
            detection = new GameDetectionService(logger);
            detection.ConfigureDefaults(settings);
        }
        detection.FullRescan = fullRescan;
        detection.CachePath = Path.Combine(Cache, "Detection");
        var found = await detection.DetectAllGamesAsync(progress, ct);
        ct.ThrowIfCancellationRequested();
        using var db = OpenDatabase();
        var games = new GameRepository(db);
        games.Reconcile(found, detection.CompletedSources, detection.IncompleteSources,
            message => logger.Log("Detection", message),
            settings.PrioritiseLaunchers, settings.LauncherPriority, settings.IncludeUninstalledGames,
            game => Enabled(game, settings));
        CompletedSources = detection.CompletedSources;
        return games.GetAll();
    }

    private static bool Enabled(DetectedGame game, AppSettings settings) => game.SourcePlatform switch
    {
        "GOG" => settings.DetectGog,
        "Epic" => settings.DetectEpic,
        "EA" => settings.DetectEa,
        "BattleNet" => settings.DetectBattleNet,
        "Xbox" => settings.DetectXbox,
        "Rockstar" => settings.DetectRockstar,
        "Ubisoft" => settings.DetectUbisoft,
        "Custom" when Path.IsPathFullyQualified(game.SourceScope) =>
            settings.CustomScanDirectories.Any(root => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
                Path.TrimEndingDirectorySeparator(game.SourceScope), StringComparison.OrdinalIgnoreCase)),
        _ => true
    };

    private static bool IsSourceEnabled(string source, string? scope, AppSettings settings)
    {
        int sep = source.IndexOf(':');
        var platform = sep >= 0 ? source[..sep] : source;
        var sourceId = sep >= 0 ? source[(sep + 1)..] : "";
        return platform switch
        {
            "GOG" => settings.DetectGog,
            "Epic" => settings.DetectEpic,
            "EA" => settings.DetectEa,
            "BattleNet" => settings.DetectBattleNet,
            "Xbox" => settings.DetectXbox,
            "Rockstar" => settings.DetectRockstar,
            "Ubisoft" => settings.DetectUbisoft,
            "Custom" => IsCustomSourceEnabled(scope, sourceId, settings),
            _ => true
        };
    }

    private static bool IsCustomSourceEnabled(string? scope, string sourceId, AppSettings settings)
    {
        if (settings.CustomScanDirectories.Count == 0) return false;
        static string NormalizeDir(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        if (!string.IsNullOrWhiteSpace(scope) && Path.IsPathFullyQualified(scope))
        {
            var target = NormalizeDir(scope);
            return settings.CustomScanDirectories.Any(root =>
                Path.IsPathFullyQualified(root) &&
                string.Equals(NormalizeDir(root), target, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(sourceId) && Path.IsPathFullyQualified(sourceId))
        {
            var target = NormalizeDir(sourceId);
            return settings.CustomScanDirectories.Any(root =>
            {
                if (!Path.IsPathFullyQualified(root)) return false;
                var dir = NormalizeDir(root);
                return string.Equals(target, dir, StringComparison.OrdinalIgnoreCase) ||
                       target.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            });
        }
        return false;
    }

    public MediaService CreateMediaService(AppSettings settings) =>
        new(settings.SteamGridDbApiKey, Path.Combine(Cache, "Media"), logger, handler);

    public void ChangeMatch(int rowId, string platform, string sourceId, int? match)
    {
        using var db = OpenDatabase();
        var repository = new GameRepository(db);
        var game = repository.GetById(rowId);
        if (game == null || game.SourcePlatform != platform || game.SourceId != sourceId)
            throw new InvalidOperationException("This library entry changed. Reload it before correcting the match.");
        game.SetGridMatch(match);
        repository.Update(game);
        RetryManualArtwork(match);
    }

    public void RetryManualArtwork(int? match)
    {
        if (match is not > 0) return;
        try { MediaService.RetryManualArtwork(Path.Combine(Cache, "Media"), match.Value); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            logger.LogError("Artwork", "Match saved, but the cached retry delay could not be cleared.", ex);
        }
    }

    private static bool Eligible(DetectedGame g, AppSettings settings) =>
        g.IsSelected && (g.IsInstalled || settings.IncludeUninstalledGames && g.IsOwned) && Enabled(g, settings);

    // Compare the fields owned by enrichment and sync. Avoid opening a write transaction or
    // issuing one conditional UPDATE per row when a fresh library has nothing to persist.
    private readonly record struct MediaState(bool VR, bool? AutoVR, uint? Store, int? Grid, bool CheckedStore,
        bool CheckedGrid, bool Review, DateTime? Retry, bool Complete, DateTime? Synced)
    {
        public static MediaState From(DetectedGame game) => new(game.IsVR, game.AutoVR, game.OfficialSteamAppId,
            game.SteamGridDbId, game.StoreChecked, game.MatchChecked, game.NeedsMatchReview,
            game.RetryAfterUtc, game.ArtworkCached, game.LastSynced);
    }

    private void SaveChanges(List<DetectedGame> games, MediaState[] before)
    {
        var changed = games.Where((game, i) => MediaState.From(game) != before[i]).ToList();
        if (changed.Count == 0) return;
        using var db = OpenDatabase();
        MediaRowsSaved += new GameRepository(db).SaveMediaResults(changed);
    }

    private async Task EnrichAndSaveAsync(MediaService media, List<DetectedGame> games, CancellationToken ct,
        bool retryUnmatched = false)
    {
        var before = games.Select(MediaState.From).ToArray();
        try { await media.EnrichAsync(games, ct, retryUnmatched, requireStoreId: _ownership?.Enabled == true); }
        finally { SaveChanges(games, before); }
    }

    public async Task<int> EnrichAsync(AppSettings settings, CancellationToken ct)
    {
        var games = Load().Where(g => Eligible(g, settings)).ToList();
        using var media = CreateMediaService(settings);
        MediaRowsSaved = 0;
        // Detection can revisit older unresolved ties. Warm sync keeps negative results cached.
        await EnrichAndSaveAsync(media, games, ct, retryUnmatched: true);
        logger.Log("Enrichment", $"{games.Count} eligible, {media.Statistics}, saved rows {MediaRowsSaved}.");
        return media.Failures;
    }

    public async Task<SyncResult> SyncAsync(AppSettings settings, bool force, CancellationToken ct,
        IProgress<string>? progress = null, IReadOnlyCollection<string>? completedSources = null, int? replayGameId = null)
    {
        if (settings.SelectedProfiles is not { Count: > 0 } profiles)
            throw new InvalidOperationException("Choose Steam profiles in Settings and save before syncing.");

        string root = settings.SteamInstallPath ?? SteamPathResolver.GetSteamInstallPath()
            ?? throw new InvalidOperationException("Steam installation not found.");
        if (!profiles.Any(id => SteamPathResolver.GetShortcutsVdfPath(id, root) != null))
            throw new InvalidOperationException("Selected Steam profiles are unavailable. Check Settings.");

        CacheWrites = GridWrites = VariantsGenerated = LiveArtworkAccepted = LiveArtworkPending = 0;
        var candidates = Load().Where(g => Enabled(g, settings)).ToList();
        var selected = candidates.Where(g => g.IsSelected &&
            (g.IsInstalled || settings.IncludeUninstalledGames && g.IsOwned)).ToList();
        if (replayGameId.HasValue)
        {
            if (force || Environment.GetEnvironmentVariable("STEAMSYNC_LIVE_ARTWORK") != "1")
                throw new InvalidOperationException("Enable live artwork in Settings first.");
            selected.RemoveAll(g => g.Id != replayGameId.Value);
        }
        SyncResult? live = null;
        if (!force && IsSteamRunning(settings))
        {
            live = new SyncResult { ShortcutsDeferred = true };
            foreach (var profile in profiles.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var path = SteamPathResolver.GetShortcutsVdfPath(profile, root)
                        ?? throw new IOException("Profile unavailable.");
                    live.ProfileAppIds[profile] = new ShortcutProfile(path).ExistingArtworkIds(selected, ct);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                    or System.Text.Json.JsonException or FormatException)
                {
                    live.Errors.Add($"Profile {profile}: artwork deferred. {ex.Message}");
                }
            }
            var mapped = live.ProfileAppIds.Values.SelectMany(map => map.Keys).ToHashSet();
            selected.RemoveAll(game => !mapped.Contains(game.SteamAppId));
            live.Messages.Add("Steam running. Checked existing artwork only. Shortcut changes require Steam to exit.");
        }
        using var media = CreateMediaService(settings);
        using var refresh = live != null && process == null && handler == null &&
            Environment.GetEnvironmentVariable("STEAMSYNC_LIVE_ARTWORK") == "1"
            ? new SteamArtworkRefresh(logger) : null;
        if (replayGameId.HasValue && refresh == null)
            throw new InvalidOperationException("Start Steam before retrying live artwork.");
        media.ReplayOnly = replayGameId.HasValue;
        media.LiveRefresh = refresh;
        progress?.Report("Checking saved matches and VR status…");
        MediaRowsSaved = 0;
        if (!media.ReplayOnly) await EnrichAndSaveAsync(media, selected, ct);

        if (live != null && _ownership?.Enabled == true && selected.Any(g => g.OfficialSteamAppId is > 0))
        {
            foreach (var (profile, map) in live.ProfileAppIds)
            {
                if (map.Count == 0) continue;
                var snapshot = await _ownership.ReadAsync(profile, ct);
                if (snapshot.Owned == null)
                    live.Messages.Add($"Profile {profile}: ownership unavailable during artwork check.");
                else
                    foreach (var game in selected.Where(snapshot.Owned.Contains)) map.Remove(game.SteamAppId);
            }
        }

        async Task Artwork(SyncResult result, CancellationToken token)
        {
            progress?.Report("Checking artwork in synchronized profiles…");
            // A legacy shortcut can have a different ID in each profile. Combine common mappings.
            var batches = new List<(Dictionary<uint, uint> Map, List<string> Grids)>();
            var available = new HashSet<string>();
            foreach (var (profile, map) in result.ProfileAppIds)
            {
                if (map.Count == 0) continue;
                var grid = SteamPathResolver.GetGridPath(profile, root);
                if (grid == null) { result.Errors.Add($"Profile {profile} became unavailable."); continue; }
                available.Add(profile);
                var existing = batches.FindIndex(b => b.Map.Count == map.Count &&
                    map.All(pair => b.Map.TryGetValue(pair.Key, out var actual) && actual == pair.Value));
                if (existing < 0) batches.Add((map, [grid]));
                else batches[existing].Grids.Add(grid);
            }

            // Keep the original detached rows so a lazy Store fallback is shared across batches
            // and persisted. Only the grid filename uses the profile-specific shortcut ID.
            var before = selected.Select(MediaState.From).ToArray();
            var complete = selected.ToDictionary(g => g.Id, _ => true);
            foreach (var (map, grids) in batches)
            {
                var games = selected.Where(g => map.ContainsKey(g.SteamAppId)).ToList();
                try { await media.SyncArtworkAsync(games, grids, token, map, progress); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Errors.Add($"Artwork cache unavailable: {ex.Message}");
                    foreach (var game in games) game.ArtworkCached = false;
                }
                foreach (var game in games) complete[game.Id] &= game.ArtworkCached;
            }
            CacheWrites = media.CacheWrites;
            GridWrites = media.GridWrites;
            LiveArtworkAccepted = refresh?.Accepted ?? 0;
            LiveArtworkPending = refresh?.Pending ?? 0;
            if (media.ReplayOnly) return;
            VariantsGenerated = media.VariantsGenerated;
            foreach (var game in selected)
            {
                if (result.ShortcutsDeferred)
                {
                    game.ArtworkCached = complete[game.Id] && profiles.All(p =>
                        result.ProfileAppIds.TryGetValue(p, out var map) && map.ContainsKey(game.SteamAppId));
                    continue;
                }
                bool Native(string profile) => result.NativeAppIds.TryGetValue(profile, out var native)
                    && native.Contains(game.SteamAppId);
                if (profiles.All(Native)) continue;
                bool synced = profiles.All(p => Native(p) ||
                    result.SyncedAppIds.TryGetValue(p, out var ids) && ids.Contains(game.SteamAppId));
                game.ArtworkCached = complete[game.Id] && synced && profiles.All(p => Native(p) || available.Contains(p));
                if (synced && result.ChangedAppIds.Contains(game.SteamAppId)) game.LastSynced = DateTime.UtcNow;
            }
            SaveChanges(selected, before);
        }

        progress?.Report("Checking shortcuts…");
        var injector = new SteamInjectorService(logger, root, process, _ownership);
        // An unattended scan must not infer deletion from a missing inventory or disconnected drive.
        bool SourceEnabled(string source, string? scope) => IsSourceEnabled(source, scope, settings) &&
            (completedSources == null || completedSources.Contains(
                string.IsNullOrEmpty(scope) ? source.Split(':', 2)[0] : scope, StringComparer.OrdinalIgnoreCase));
        var sync = live ?? (force
            ? await injector.ForceSyncAsync(candidates, profiles, settings.IncludeUninstalledGames, ct, Artwork, SourceEnabled)
            : await injector.SyncAsync(candidates, profiles, settings.IncludeUninstalledGames, ct, SourceEnabled));
        if (!force) await Artwork(sync, ct);
        if (media.Failures > 0) sync.Errors.Add($"{media.Failures} media requests or file operations failed. Check Logs.");
        foreach (var message in sync.Messages.Concat(sync.Errors)) logger.Log("Sync", message);
        logger.Log("Sync", $"VDF writes {sync.FilesWritten}, {media.Statistics}, saved rows {MediaRowsSaved}.");
        return sync;
    }
}
