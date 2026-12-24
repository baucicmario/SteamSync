using SteamSync.Core.Logging;
using SteamSync.Core.Models;

namespace SteamSync.Core.Detection;

/// <summary>
/// Orchestrates all game detectors and merges results into a unified list.
/// Remote enrichment and shortcut identity are handled after local discovery.
/// </summary>
public class GameDetectionService
{
    private readonly List<IGameDetector> _detectors = new();
    private readonly SyncLogger _logger;

    /// <summary>Whether to include uninstalled games in detection results.</summary>
    public bool IncludeUninstalledGames { get; set; }
    public string? CachePath { get; set; }
    public bool FullRescan { get; set; }
    public int CacheHits { get; private set; }
    public IReadOnlyCollection<string> CompletedSources { get; private set; } = [];
    public IReadOnlyCollection<string> IncompleteSources { get; private set; } = [];
    internal IReadOnlyList<string> RegisteredPlatforms => _detectors.Select(d => d.PlatformId).ToArray();

    public GameDetectionService(SyncLogger? logger = null)
    {
        _logger = logger ?? new SyncLogger();
    }

    /// <summary>
    /// Registers a detector to be used during game scanning.
    /// </summary>
    public void RegisterDetector(IGameDetector detector)
    {
        _detectors.Add(detector);
    }

    /// <summary>
    /// Configures the default set of detectors based on application settings.
    /// </summary>
    public void ConfigureDefaults(AppSettings settings)
    {
        _detectors.Clear();
        IncludeUninstalledGames = settings.IncludeUninstalledGames;

        if (settings.DetectEpic)
            _detectors.Add(new EpicGamesDetector(settings.IncludeUninstalledGames));

        if (settings.DetectGog)
            _detectors.Add(new GogDetector(settings.IncludeUninstalledGames));

        if (settings.DetectUbisoft)
            _detectors.Add(new UbisoftDetector(settings.IncludeUninstalledGames));

        if (settings.DetectEa)
            _detectors.Add(new EaAppDetector(settings.IncludeUninstalledGames));

        if (settings.DetectBattleNet)
            _detectors.Add(new BattleNetDetector(settings.IncludeUninstalledGames));

        if (settings.DetectRockstar)
            _detectors.Add(new RockstarDetector(settings.IncludeUninstalledGames));

        if (settings.DetectXbox)
            _detectors.Add(new XboxDetector());

        foreach (var root in settings.CustomScanDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
            _detectors.Add(new CustomFolderScanner([root], _logger));

        _logger.Log("Detection", $"Configured {_detectors.Count} detector(s): {string.Join(", ", _detectors.Select(d => d.Name))}");
    }

    /// <summary>
    /// Runs all registered detectors and returns a deduplicated, merged list of games.
    /// Reports progress via the optional callback.
    /// </summary>
    public async Task<List<DetectedGame>> DetectAllGamesAsync(
        IProgress<(string detectorName, int gamesFound)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CompletedSources = [];
        IncompleteSources = [];
        CacheHits = 0;
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var incomplete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byProduct = new Dictionary<string, DetectedGame>(StringComparer.OrdinalIgnoreCase);
        var cache = CachePath == null ? null : new DiscoveryCache(CachePath, FullRescan, _logger);
        foreach (var detector in _detectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scope = detector.PlatformId;
            try
            {
                if (detector is DetectorStatus status) status.Cache = cache;
                int hits = cache?.Hits ?? 0, misses = cache?.Misses ?? 0;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var games = await detector.DetectGamesAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var game in games)
                {
                    if (!IncludeUninstalledGames && !game.IsInstalled) continue;
                    game.SourcePlatform = game.Platform;
                    if (string.IsNullOrWhiteSpace(game.SourceScope)) game.SourceScope = scope;
                    if (string.IsNullOrWhiteSpace(game.SourceTitle)) game.SourceTitle = game.Title;
                    if (string.IsNullOrWhiteSpace(game.SourceId))
                    {
                        // Third-party detectors may supply only a launch target. Never merge by title alone.
                        game.SourceId = !string.IsNullOrWhiteSpace(game.ExePath)
                            ? $"{game.ExePath}|{game.LaunchArguments}"
                            : $"unresolved:{game.Title}|{game.LaunchArguments}";
                    }
                    LauncherActions.Configure(game);
                    var key = $"{game.Platform}\0{game.SourceId}";
                    if (!byProduct.TryGetValue(key, out var previous) || (!previous.IsInstalled && game.IsInstalled))
                        byProduct[key] = game;
                }
                if (detector is DetectorStatus observed)
                {
                    foreach (var notice in observed.Notices.Take(10)) _logger.Log(detector.Name, notice);
                    foreach (var warning in observed.Warnings.Take(10)) _logger.LogError(detector.Name, warning);
                    if (observed.Warnings.Count > 10)
                        _logger.LogError(detector.Name, $"{observed.Warnings.Count - 10} more warnings");
                    if (detector is CustomFolderScanner custom)
                    {
                        completed.UnionWith(custom.CompletedRoots);
                        incomplete.UnionWith(custom.IncompleteRoots);
                    }
                    else if (observed.CanReconcile) completed.Add(scope);
                    else incomplete.Add(scope);
                }
                else incomplete.Add(scope);
                _logger.Log("Detection", $"{detector.Name} found {games.Count} game(s) in {timer.ElapsedMilliseconds}ms. Metadata hits {(cache?.Hits ?? 0) - hits}, misses {(cache?.Misses ?? 0) - misses}.");
                progress?.Report((detector.Name, games.Count));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                incomplete.Add(scope);
                _logger.LogError("Detection", $"{detector.Name} failed", ex);
                progress?.Report((detector.Name, 0));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        cache?.Save();
        CacheHits = cache?.Hits ?? 0;
        completed.ExceptWith(incomplete);
        CompletedSources = completed;
        IncompleteSources = incomplete;
        _logger.Log("Detection", $"{byProduct.Count} local games, {CacheHits} unchanged metadata files reused.");
        return byProduct.Values.OrderBy(g => g.Title).ToList();
    }
}
