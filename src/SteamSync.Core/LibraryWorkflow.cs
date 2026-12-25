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
    internal Func<SteamArtworkRefresh>? LiveSessionFactory { get; init; }
    private HashSet<uint> _detected = [];
    private string? _lastLiveProfile;
    private Dictionary<uint, uint> _lastLiveAdded = [];

    private SteamArtworkRefresh? OpenLiveSession() => LiveSessionFactory?.Invoke() ??
        (process == null && handler == null ? new SteamArtworkRefresh(logger) : null);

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
        _detected = found.Where(g => g.IsInstalled).Select(g => g.SteamAppId).ToHashSet();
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

    // Detection must never fall through to a full disk sync, even if Steam exits mid-scan.
    public async Task<string?> TryAddDetectedAsync(AppSettings settings, CancellationToken ct)
    {
        _lastLiveProfile = null;
        _lastLiveAdded = [];
        if (!settings.UseLiveArtwork) return null;
        var all = Load();
        var additions = _detected.Count == 0 ? [] : all.Where(g =>
            _detected.Contains(g.SteamAppId) && g.IsInstalled && !g.IsInstalling && Eligible(g, settings)).ToList();
        var removals = CompletedSources.Count == 0 ? [] : all.Where(g =>
            ShortcutProfile.IsDisappearedCustom(g, g.SourcePlatform) &&
            IsSourceEnabled(g.SourcePlatform + ":" + g.SourceId, g.SourceScope, settings) &&
            CompletedSources.Contains(g.SourceScope, StringComparer.OrdinalIgnoreCase)).ToList();
        if (additions.Count == 0 && removals.Count == 0) return null;
        if (settings.SelectedProfiles is not { Count: > 0 })
            return additions.Count > 0 ? "Live add deferred. Select the signed-in Steam profile and save Settings." : null;
        try
        {
            if (!IsSteamRunning(settings)) return null;
            using var session = OpenLiveSession();
            if (session == null) return null;
            bool ownershipChecked = false;
            bool ownershipIncomplete = false;
            string? ownershipDefer = null;
            if (additions.Count > 0 && _ownership?.Enabled == true &&
                session.CurrentProfile is { } active && settings.SelectedProfiles.Contains(active))
            {
                (ownershipIncomplete, ownershipDefer) = await FilterNativeOwnedAsync(settings, active, additions, ct);
                ownershipChecked = true;
            }
            var (removeMsg, customPlays) = removals.Count == 0 && additions.Count == 0 ? (null, null) :
                await RemoveLiveAsync(settings, session, removals, null, CompletedSources, ct, additions);
            var addMsg = ownershipDefer != null ? Defer(settings, ownershipDefer) :
                additions.Count == 0 ? (ownershipIncomplete ? Defer(settings, "Steam Store lookup incomplete") : null) :
                await AddLiveAsync(settings, session, additions, null, ct, customPlays, ownershipChecked, ownershipIncomplete);
            var message = CombineLiveMessages(removeMsg, addMsg);
            if (message != null) logger.Log("Sync", message);
            return message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return Defer(settings, "could not verify Steam or its shortcut data", additions.Count == 0);
        }
    }

    // Apply artwork only to shortcuts added by the preceding live detection pass, without touching shortcuts.vdf.
    public async Task<string?> SyncLiveArtworkAsync(AppSettings settings, CancellationToken ct, bool enrich = false)
    {
        var profile = _lastLiveProfile;
        var map = _lastLiveAdded;
        _lastLiveProfile = null;
        _lastLiveAdded = [];
        if (!settings.UseLiveArtwork || string.IsNullOrEmpty(profile) || map.Count == 0 ||
            settings.SelectedProfiles?.Contains(profile) != true)
            return null;
        try
        {
            if (!IsSteamRunning(settings)) return null;
            var root = settings.SteamInstallPath ?? SteamPathResolver.GetSteamInstallPath();
            var grid = root == null ? null : SteamPathResolver.GetGridPath(profile, root);
            if (grid == null) return null;
            var games = Load().Where(g => map.ContainsKey(g.SteamAppId) && Eligible(g, settings)).ToList();
            if (games.Count == 0) return null;
            using var refresh = OpenLiveSession();
            if (refresh == null || refresh.CurrentProfile != profile) return null;
            using var media = CreateMediaService(settings);
            media.LiveRefresh = refresh;
            media.RepaintAppIds = map.Values.ToHashSet();
            CacheWrites = GridWrites = VariantsGenerated = LiveArtworkAccepted = LiveArtworkPending = MediaRowsSaved = 0;
            if (enrich) await EnrichAndSaveAsync(media, games, ct);
            var before = games.Select(MediaState.From).ToArray();
            try { await media.SyncArtworkAsync(games, [grid], ct, map); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError("Artwork", $"Artwork cache unavailable: {ex.Message}", ex);
                foreach (var game in games) game.ArtworkCached = false;
            }
            if (settings.SelectedProfiles.All(p => p == profile))
                SaveChanges(games, before);
            CacheWrites = media.CacheWrites;
            GridWrites = media.GridWrites;
            VariantsGenerated = media.VariantsGenerated;
            LiveArtworkAccepted = refresh.Accepted;
            LiveArtworkPending = refresh.Pending;
            logger.Log("Sync", $"Live detection artwork for profile {profile}: {media.Statistics}, accepted {LiveArtworkAccepted}, pending {LiveArtworkPending}.");
            if (media.Failures > 0) return "Artwork sync had failures. Check Logs.";
            if (LiveArtworkPending > 0) return $"{GridWrites} artwork file{(GridWrites == 1 ? "" : "s")} updated, {LiveArtworkPending} pending repaint.";
            if (GridWrites > 0) return $"{GridWrites} artwork file{(GridWrites == 1 ? "" : "s")} updated.";
            return LiveArtworkAccepted > 0 ? "Live artwork refreshed." : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogError("Artwork", "Live detection artwork skipped.", ex);
            return "Artwork sync deferred. Check Logs.";
        }
    }

    private static string? CombineLiveMessages(string? first, string? second) =>
        first == null ? second : second == null ? first : first + " " + second;

    private static string Defer(AppSettings settings, string reason, bool removal = false) =>
        $"Live {(removal ? "remove" : "add")} deferred ({reason}). " + (settings.AutoSyncEnabled
            ? "Automatic sync will retry after Steam exits." : "Sync after Steam exits.");

    private async Task<(bool Incomplete, string? DeferReason)> FilterNativeOwnedAsync(
        AppSettings settings, string profile, List<DetectedGame> games, CancellationToken ct, bool enrichUnchecked = true)
    {
        if (enrichUnchecked)
        {
            // Direct discovery can precede enrichment. Resolve ownership
            // before sending a shortcut, even for a monitor-only scan.
            var uncheckedGames = games.Where(g => !g.StoreChecked && g.OfficialSteamAppId == null).ToList();
            if (uncheckedGames.Count != 0)
            {
                using var media = CreateMediaService(settings);
                await EnrichAndSaveAsync(media, uncheckedGames, ct);
            }
        }
        if (games.Any(g => g.OfficialSteamAppId is > 0))
        {
            var snapshot = await _ownership!.ReadAsync(profile, ct);
            if (snapshot.Owned == null)
            {
                games.Clear();
                return (false, "Steam ownership unavailable");
            }
            games.RemoveAll(snapshot.Owned.Contains);
        }
        bool incomplete = games.RemoveAll(g => g.OfficialSteamAppId == null && !g.StoreChecked) > 0;
        return (incomplete, null);
    }

    private async Task<(string? Message, Dictionary<string, (string Exe, string StartDir, string Arguments)>? CustomPlays)> RemoveLiveAsync(
        AppSettings settings, SteamArtworkRefresh session,
        IReadOnlyList<DetectedGame> candidates, SyncResult? result,
        IReadOnlyCollection<string>? completedSources, CancellationToken ct,
        IReadOnlyList<DetectedGame>? replaceableInstalled = null)
    {
        bool SourceEnabled(string source, string? scope) => IsSourceEnabled(source, scope, settings) &&
            (completedSources == null || completedSources.Contains(
                string.IsNullOrEmpty(scope) ? source.Split(':', 2)[0] : scope, StringComparer.OrdinalIgnoreCase));
        bool ReplaceSourceEnabled(string source, string? scope) => IsSourceEnabled(source, scope, settings);
        var games = candidates.Where(g =>
            ShortcutProfile.IsDisappearedCustom(g, g.SourcePlatform) &&
            SourceEnabled(g.SourcePlatform + ":" + g.SourceId, g.SourceScope)).ToList();
        var replaceable = replaceableInstalled?.Where(g =>
            g.IsSelected && g.IsInstalled && !g.IsInstalling &&
            ReplaceSourceEnabled(g.SourcePlatform + ":" + g.SourceId, g.SourceScope)).ToList() ?? [];
        if (games.Count == 0 && replaceable.Count == 0) return (null, null);
        try
        {
            var profile = session.CurrentProfile;
            if (profile == null || settings.SelectedProfiles?.Contains(profile) != true)
            {
                bool anyRemovable = games.Count > 0 && settings.SelectedProfiles?.Distinct().Any(id =>
                {
                    var candidatePath = SteamPathResolver.GetShortcutsVdfPath(id, settings.SteamInstallPath);
                    return candidatePath != null && new ShortcutProfile(candidatePath).HasRemovableLive(games, SourceEnabled);
                }) == true;
                return (anyRemovable ? Defer(settings, "active Steam profile unknown or not selected", removal: true) : null, null);
            }
            var path = SteamPathResolver.GetShortcutsVdfPath(profile, settings.SteamInstallPath);
            if (path == null || result != null && !result.ProfileAppIds.ContainsKey(profile))
                return (Defer(settings, "active Steam profile unavailable", removal: true), null);
            var map = result?.ProfileAppIds[profile];
            var (removed, reason, customPlays) = await Task.Run(() => new ShortcutProfile(path).RemoveLive(games,
                (id, title, token) => session.RemoveShortcutAsync(profile, id, title, token),
                ReplaceSourceEnabled, map, ct, replaceable), ct);
            if (result != null) result.ShortcutsRemoved += removed;
            string? message = removed > 0 ? $"Steam removed {removed} live shortcut{(removed == 1 ? "" : "s")}." : null;
            if (reason != null) return ((message == null ? "" : message + " ") + Defer(settings, reason, removal: games.Count > 0), customPlays);
            return (message, customPlays);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return (Defer(settings, "could not verify Steam or its shortcut data", removal: games.Count > 0), null);
        }
    }

    private async Task<string?> AddLiveAsync(AppSettings settings, SteamArtworkRefresh session,
        List<DetectedGame> selected, SyncResult? result, CancellationToken ct,
        IReadOnlyDictionary<string, (string Exe, string StartDir, string Arguments)>? customPlays = null,
        bool ownershipChecked = false, bool ownershipIncomplete = false)
    {
        var games = selected.Where(g => g.IsInstalled && !g.IsInstalling).ToList();
        if (games.Count == 0) return null;
        try
        {
            var profile = session.CurrentProfile;
            if (profile == null || settings.SelectedProfiles?.Contains(profile) != true)
                return Defer(settings, "active Steam profile unknown or not selected");
            var path = SteamPathResolver.GetShortcutsVdfPath(profile, settings.SteamInstallPath);
            if (path == null || result != null && !result.ProfileAppIds.ContainsKey(profile))
                return Defer(settings, "active Steam profile unavailable");
            var map = result?.ProfileAppIds[profile] ?? [];
            games.RemoveAll(g => map.ContainsKey(g.SteamAppId));
            if (games.Count == 0) return null;
            bool incomplete = ownershipIncomplete;
            if (_ownership?.Enabled == true && !ownershipChecked)
            {
                var (checkIncomplete, deferReason) = await FilterNativeOwnedAsync(settings, profile, games, ct, enrichUnchecked: result == null);
                if (deferReason != null) return Defer(settings, deferReason);
                incomplete = checkIncomplete;
                if (games.Count == 0 && incomplete) return Defer(settings, "Steam Store lookup incomplete");
                if (games.Count == 0) return null;
            }
            var (added, reason) = await Task.Run(() => new ShortcutProfile(path).AddLive(games,
                (shortcut, reserved, token) => session.AddShortcutAsync(profile, shortcut, reserved, token),
                map, ct, customPlays), ct);
            if (result != null) result.ShortcutsAdded = added;
            else if (added > 0)
            {
                _lastLiveProfile = profile;
                _lastLiveAdded = new Dictionary<uint, uint>(map);
            }
            if (incomplete) reason ??= "Steam Store lookup incomplete";
            string? message = added > 0 ? $"Steam added {added} live shortcut{(added == 1 ? "" : "s")}." : null;
            if (reason != null) return (message == null ? "" : message + " ") + Defer(settings, reason);
            return message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return Defer(settings, "could not verify Steam or its shortcut data");
        }
    }

    private async Task<string?> ApplyLiveSortAsAsync(AppSettings settings, SteamArtworkRefresh session,
        IReadOnlyList<DetectedGame> candidates, CancellationToken ct)
    {
        try
        {
            var profile = session.CurrentProfile;
            if (profile == null || settings.SelectedProfiles?.Contains(profile) != true) return null;
            var path = SteamPathResolver.GetShortcutsVdfPath(profile, settings.SteamInstallPath);
            if (path == null) return null;
            bool SourceEnabled(string source, string? scope) => IsSourceEnabled(source, scope, settings);
            var (updated, reason) = await Task.Run(() => new ShortcutProfile(path).ApplyLiveSortAs(
                candidates, settings.SortUninstalledLast,
                (id, title, sortAs, token) => session.SetShortcutSortAsAsync(profile, id, title, sortAs, token),
                SourceEnabled, ct), ct);
            string? message = updated > 0 ? $"Steam updated sort order for {updated} live shortcut{(updated == 1 ? "" : "s")}." : null;
            if (reason != null) return (message == null ? "" : message + " ") + $"Live sort order deferred ({reason}).";
            return message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return "Live sort order deferred (could not verify Steam or its shortcut data).";
        }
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
            if (force || !settings.UseLiveArtwork)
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
            selected.RemoveAll(game => !mapped.Contains(game.SteamAppId) &&
                (!settings.UseLiveArtwork || replayGameId.HasValue || !game.IsInstalled));
            live.Messages.Add("Steam running. Disk shortcut edits wait until Steam exits.");
        }
        using var media = CreateMediaService(settings);
        using var refresh = live != null && settings.UseLiveArtwork ? OpenLiveSession() : null;
        if (replayGameId.HasValue && refresh == null)
            throw new InvalidOperationException("Start Steam before retrying live artwork.");
        media.ReplayOnly = replayGameId.HasValue;
        media.LiveRefresh = refresh;
        progress?.Report("Checking saved matches and VR status…");
        MediaRowsSaved = 0;
        bool enrichFirst = live == null || refresh == null || _ownership?.Enabled == true;
        if (!media.ReplayOnly && enrichFirst) await EnrichAndSaveAsync(media, selected, ct);

        var ownedByProfile = new Dictionary<string, SteamOwnership.Library>();
        if (live != null && _ownership?.Enabled == true && selected.Any(g => g.OfficialSteamAppId is > 0))
        {
            foreach (var (profile, map) in live.ProfileAppIds)
            {
                if (map.Count == 0) continue;
                var snapshot = await _ownership.ReadAsync(profile, ct);
                if (snapshot.Owned == null)
                    live.Messages.Add($"Profile {profile}: ownership unavailable during artwork check.");
                else
                {
                    ownedByProfile[profile] = snapshot.Owned;
                    foreach (var game in selected.Where(snapshot.Owned.Contains)) map.Remove(game.SteamAppId);
                }
            }
        }

        if (live != null && refresh != null && !media.ReplayOnly)
        {
            var replaceable = selected.Where(g => g.IsInstalled && !g.IsInstalling).ToList();
            bool ownershipChecked = false;
            bool ownershipIncomplete = false;
            string? ownershipDefer = null;
            if (_ownership?.Enabled == true && refresh.CurrentProfile is { } active &&
                settings.SelectedProfiles?.Contains(active) == true)
            {
                if (ownedByProfile.TryGetValue(active, out var knownOwned))
                    replaceable.RemoveAll(knownOwned.Contains);
                else
                {
                    var installedBefore = replaceable.ToHashSet();
                    (ownershipIncomplete, ownershipDefer) = await FilterNativeOwnedAsync(settings, active, replaceable, ct, enrichUnchecked: false);
                    var rejected = installedBefore.Except(replaceable).ToHashSet();
                    if (rejected.Count > 0) selected.RemoveAll(rejected.Contains);
                    ownershipChecked = true;
                }
            }
            var (removeMsg, customPlays) = await RemoveLiveAsync(settings, refresh, candidates, live, completedSources, ct, replaceable);
            var addMsg = ownershipDefer != null ? Defer(settings, ownershipDefer) :
                await AddLiveAsync(settings, refresh, selected, live, ct, customPlays, ownershipChecked, ownershipIncomplete);
            var sortMsg = await ApplyLiveSortAsAsync(settings, refresh, candidates, ct);
            live.LiveShortcutMessage = CombineLiveMessages(CombineLiveMessages(removeMsg, addMsg), sortMsg);
            if (live.LiveShortcutMessage != null) live.Messages.Add(live.LiveShortcutMessage);
            var mapped = live.ProfileAppIds.Values.SelectMany(map => map.Keys).ToHashSet();
            selected.RemoveAll(game => !mapped.Contains(game.SteamAppId));
            if (!enrichFirst) await EnrichAndSaveAsync(media, selected, ct);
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
            ? await injector.ForceSyncAsync(candidates, profiles, settings.IncludeUninstalledGames, ct, Artwork, SourceEnabled, settings.SortUninstalledLast)
            : await injector.SyncAsync(candidates, profiles, settings.IncludeUninstalledGames, ct, SourceEnabled, settings.SortUninstalledLast));
        if (!force) await Artwork(sync, ct);
        if (media.Failures > 0) sync.Errors.Add($"{media.Failures} media requests or file operations failed. Check Logs.");
        foreach (var message in sync.Messages.Concat(sync.Errors)) logger.Log("Sync", message);
        logger.Log("Sync", $"VDF writes {sync.FilesWritten}, {media.Statistics}, saved rows {MediaRowsSaved}.");
        return sync;
    }
}
