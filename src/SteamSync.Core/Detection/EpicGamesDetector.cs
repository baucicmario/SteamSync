using System.Text.Json;
using SteamSync.Core.Models;

namespace SteamSync.Core.Detection;

/// <summary>
/// Reads Epic Games Store manifests from legacy ProgramData or the newer eglv2 JSONL journal
/// to detect installed games, and reads the launcher catalog cache for metadata and owned
/// (but uninstalled) games.
/// </summary>
public class EpicGamesDetector : DetectorStatus, IGameDetector
{
    public string Name => "Epic Games";
    public string PlatformId => "Epic";

    internal static readonly string ManifestsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Epic", "EpicGamesLauncher", "Data", "Manifests");

    private static readonly string CatalogCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Epic", "EpicGamesLauncher", "Data", "Catalog", "catcache.bin");

    private static readonly HashSet<string> ExcludedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "software", "digitalextras", "plugins", "plugins/engine", "engines", "engines/preview",
        "engines/ue4", "engines/ue5", "engines/unstable", "asset-format", "type", "type/asset",
        "type/format-item", "projects", "projects/completeprojects", "projects/tutorials",
        "developer", "audience", "hidden", "appproxy", "subscription", "bundles"
    };

    private static readonly HashSet<string> ExcludedNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "ue", "poodle", "epic"
    };

    private static readonly string[] ExcludedTitlePatterns = new[]
    {
        @"\b(Soundtrack|Sound Track|Art Book|Artbook|Wallpaper|HD Wallpaper)\b",
        @"\b(Beta|Tech Beta|Public Testing|Playtest)\b",
        @"\b(Promotion|Promo|Discount|Audience|Marker)\b",
        @"\b(Twinmotion|RealityCapture|RealityScan|Unreal Engine)\b",
        @"\b(Expansion Pack|DLC|Addon|Add-on|Outfit|Skin Pack)\b"
    };

    private readonly bool _includeUninstalled;
    private readonly string _manifestsPath;
    private readonly string _catalogPath;
    private readonly IReadOnlyList<string> _eglv2Paths;

    public EpicGamesDetector(bool includeUninstalled = true, string? dataPath = null, string? eglv2Path = null)
    {
        _includeUninstalled = includeUninstalled;
        _manifestsPath = dataPath == null ? ManifestsPath : Path.Combine(dataPath, "Manifests");
        _catalogPath = dataPath == null ? CatalogCachePath : Path.Combine(dataPath, "Catalog", "catcache.bin");
        _eglv2Paths = eglv2Path != null
            ? [eglv2Path]
            : dataPath != null
                ? [dataPath]
                : GetDefaultEglv2Paths();
    }

    public async Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
    {
        StartScan(cancellationToken);
        var gamesMap = new Dictionary<string, DetectedGame>(StringComparer.OrdinalIgnoreCase);
        bool anyInventoryFound = false;

        // 1. Scan legacy ProgramData manifests
        try
        {
            if (Directory.Exists(_manifestsPath))
            {
                anyInventoryFound = true;
                foreach (var file in new DirectoryInfo(_manifestsPath).EnumerateFiles("*.item"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var manifest = Cache == null ? ReadManifest(file) : Cache.Read(file, () => ReadManifest(file));
                        if (manifest == null) continue;
                        if (!CheckInstall(manifest.Directory) || !File.Exists(manifest.Executable))
                        {
                            Warn($"Cannot verify installed executable in {file.Name}");
                            continue;
                        }
                        var game = new DetectedGame
                        {
                            Title = manifest.Title,
                            SourceId = manifest.Id,
                            Platform = PlatformId,
                            IsOwned = true,
                            IsInstalled = true,
                            ExePath = manifest.Executable,
                            StartDir = manifest.Directory
                        };
                        SetInstaller(game, manifest.Namespace, manifest.Artifact, null);
                        gamesMap[manifest.Id] = game;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Warn($"Cannot read {file.Name}: {ex.Message}");
                    }
                }
                InventoryRead = true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn($"Error reading manifests: {ex.Message}");
        }

        // 2. Scan eglv2 installations.jsonl and catalog-cache.json
        var v2Catalog = new Dictionary<string, CatalogParseResult>(StringComparer.OrdinalIgnoreCase);
        var v2JournalEntries = new List<JournalEntry>();
        foreach (var v2Root in _eglv2Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var journalPath = Path.Combine(v2Root, "installations.jsonl");
            if (File.Exists(journalPath))
            {
                anyInventoryFound = true;
                try
                {
                    var file = new FileInfo(journalPath);
                    var read = Cache == null
                        ? ReadInstallationsJournal(file)
                        : Cache.Read(file, () => ReadInstallationsJournal(file));
                    foreach (var warning in read.Warnings) Warn(warning);
                    v2JournalEntries.AddRange(read.Entries);
                    InventoryRead = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Warn($"Error reading installations.jsonl: {ex.Message}");
                }
            }
        }

        if (v2JournalEntries.Count > 0 || _includeUninstalled)
        {
            foreach (var v2Root in _eglv2Paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var v2CatalogPath = Path.Combine(v2Root, "cache", "prod", "catalog-cache.json");
                if (File.Exists(v2CatalogPath))
                {
                    await LoadV2CatalogAsync(v2CatalogPath, v2Catalog, cancellationToken);
                }
            }
        }

        foreach (var entry in v2JournalEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = string.IsNullOrWhiteSpace(entry.ItemId) ? null : entry.ItemId;
            if (!entry.Complete)
            {
                var label = id ?? entry.ArtifactId ?? entry.InstallationId;
                // eglv2 retains incomplete entries in its append-only journal after uninstall.
                // Only warn (blocking reconciliation) when installation files still exist or cannot be verified locally.
                if (string.IsNullOrWhiteSpace(entry.Directory) ||
                    IsMissingLocalDirectory(entry.Directory) ||
                    IsEmptyLocalDirectory(entry.Directory))
                {
                    Notice($"Ignoring incomplete Epic entry {label}; installation files are absent.");
                    continue;
                }
                Warn($"Installation incomplete for {label}. Confirm on a later scan.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(entry.Directory) || string.IsNullOrWhiteSpace(entry.LaunchExecutable) ||
                !Path.IsPathFullyQualified(entry.Directory) || Path.IsPathRooted(entry.LaunchExecutable) ||
                !entry.LaunchExecutable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Warn($"Missing or invalid launch path for Epic installation {id ?? entry.InstallationId}.");
                continue;
            }
            var exePath = Path.GetFullPath(entry.LaunchExecutable, entry.Directory);
            if (!exePath.StartsWith(Path.TrimEndingDirectorySeparator(entry.Directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                Warn($"Launch path outside installation for Epic installation {id ?? entry.InstallationId}.");
                continue;
            }
            if (!CheckInstall(entry.Directory) || !File.Exists(exePath))
            {
                Warn($"Cannot verify installed executable for Epic installation {id ?? entry.InstallationId}.");
                continue;
            }

            var sourceId = id ?? "path:" + entry.Directory;
            if (gamesMap.ContainsKey(sourceId))
                continue;

            string? title = null;
            string? storeSlug = null;
            string? ns = entry.Namespace;
            if (id != null && v2Catalog.TryGetValue(id, out var catalogInfo))
            {
                if (catalogInfo.Rejected)
                    continue;
                var item = catalogInfo.Item!;
                title = item.Title;
                storeSlug = item.StoreSlug;
                if (string.IsNullOrWhiteSpace(ns)) ns = item.Namespace;
            }
            else
            {
                title = Path.GetFileName(Path.TrimEndingDirectorySeparator(entry.Directory));
                if (string.IsNullOrWhiteSpace(title)) title = entry.ArtifactId;
                if (string.IsNullOrWhiteSpace(title) || IsExcludedTitle(title))
                    continue;
                Notice($"Using fallback title for Epic installation {sourceId}; catalog metadata missing.");
            }

            var game = new DetectedGame
            {
                Title = title,
                SourceId = sourceId,
                Platform = PlatformId,
                IsOwned = true,
                IsInstalled = true,
                ExePath = exePath,
                StartDir = entry.Directory
            };
            SetInstaller(game, ns, entry.ArtifactId, storeSlug);
            gamesMap[sourceId] = game;
        }

        if (!anyInventoryFound)
        {
            Notice("No Epic inventory found (neither legacy Manifests nor eglv2 installations.jsonl).");
        }

        // 3. Add uninstalled catalog items from legacy catcache.bin and eglv2 catalog-cache.json
        if (_includeUninstalled)
        {
            if (File.Exists(_catalogPath))
            {
                try
                {
                    var base64 = await File.ReadAllTextAsync(_catalogPath, cancellationToken);
                    var bytes = Convert.FromBase64String(base64);
                    var json = System.Text.Encoding.UTF8.GetString(bytes);

                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var parsed = ParseCatalogItem(item);
                            if (parsed.Item == null || gamesMap.ContainsKey(parsed.Item.Id))
                                continue;
                            AddUninstalledCatalogGame(gamesMap, parsed.Item);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Warn($"Error reading catalog cache: {ex.Message}");
                }
            }

            foreach (var parsed in v2Catalog.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (parsed.Item == null || gamesMap.ContainsKey(parsed.Item.Id))
                    continue;
                AddUninstalledCatalogGame(gamesMap, parsed.Item);
            }
        }

        return gamesMap.Values.ToList();
    }

    private void AddUninstalledCatalogGame(Dictionary<string, DetectedGame> gamesMap, CatalogItem item)
    {
        var game = new DetectedGame
        {
            Title = item.Title,
            SourceId = item.Id,
            Platform = PlatformId,
            IsOwned = true
        };
        SetInstaller(game, item.Namespace, item.Artifact, item.StoreSlug);
        gamesMap[item.Id] = game;
    }

    private async Task LoadV2CatalogAsync(
        string catalogPath,
        Dictionary<string, CatalogParseResult> target,
        CancellationToken cancellationToken)
    {
        try
        {
            using var stream = File.OpenRead(catalogPath);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Object)
            {
                Warn($"Unsupported Epic catalog cache format: {Path.GetFileName(catalogPath)}");
                return;
            }

            foreach (var prop in items.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (prop.Value.ValueKind != JsonValueKind.Object ||
                    !prop.Value.TryGetProperty("item", out var item) ||
                    item.ValueKind != JsonValueKind.Object)
                    continue;

                var parsed = ParseCatalogItem(item);
                var key = parsed.Item?.Id ?? prop.Name;
                if (!string.IsNullOrWhiteSpace(key) && !target.ContainsKey(key))
                    target[key] = parsed;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn($"Error reading eglv2 catalog cache: {ex.Message}");
        }
    }

    private sealed record CatalogItem(string Id, string Title, string Namespace, string? Artifact, string? StoreSlug);
    private sealed record CatalogParseResult(CatalogItem? Item, bool Rejected);

    private static CatalogParseResult ParseCatalogItem(JsonElement item)
    {
        var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        var title = item.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;
        var ns = item.TryGetProperty("namespace", out var nsProp) ? nsProp.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
            return new CatalogParseResult(null, false);

        if (!string.IsNullOrEmpty(ns) && ExcludedNamespaces.Contains(ns))
            return new CatalogParseResult(null, true);

        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (item.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array)
        {
            foreach (var cat in cats.EnumerateArray())
            {
                if (cat.ValueKind == JsonValueKind.Object && cat.TryGetProperty("path", out var pathProp))
                {
                    var path = pathProp.GetString();
                    if (!string.IsNullOrEmpty(path)) categories.Add(path);
                }
            }
        }

        // Must belong to a valid game category
        bool hasValidCategory = categories.Contains("games") ||
                                categories.Contains("games/experience") ||
                                categories.Contains("applications") ||
                                categories.Contains("application") ||
                                categories.Contains("freegames");

        if (!hasValidCategory)
            return new CatalogParseResult(null, true);

        // Reject excluded non-game categories
        if (categories.Any(c => ExcludedCategories.Contains(c) ||
                                c.StartsWith("engines/", StringComparison.OrdinalIgnoreCase) ||
                                c.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase) ||
                                c.StartsWith("projects/", StringComparison.OrdinalIgnoreCase) ||
                                c.StartsWith("asset-format/", StringComparison.OrdinalIgnoreCase)))
            return new CatalogParseResult(null, true);

        // Filter unlaunchable addons / DLCs
        bool isAddon = categories.Contains("addons") || categories.Contains("addons/durable");
        bool isLaunchableAddon = categories.Contains("addons/launchable");
        if (isAddon && !isLaunchableAddon)
            return new CatalogParseResult(null, true);

        // Check mainGameItem (if it points to another main game item, it's a DLC)
        if (item.TryGetProperty("mainGameItem", out var mainGameProp) && !isLaunchableAddon)
        {
            if (mainGameProp.ValueKind == JsonValueKind.Object && mainGameProp.TryGetProperty("id", out var mgId))
            {
                var mgIdStr = mgId.GetString();
                if (!string.IsNullOrWhiteSpace(mgIdStr))
                    return new CatalogParseResult(null, true);
            }
        }

        if (IsExcludedTitle(title))
            return new CatalogParseResult(null, true);

        string? storeSlug = null;
        if (item.TryGetProperty("customAttributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            if (attrs.TryGetProperty("com.epicgames.app.productSlug", out var attr) && attr.ValueKind == JsonValueKind.Object)
            {
                var val = attr.TryGetProperty("value", out var v) ? v.GetString() : null;
                if (!string.IsNullOrEmpty(val))
                {
                    storeSlug = val.Replace("/home", "").Split('/')[0];
                }
            }
        }

        // Multiple artifacts can denote editions or different platforms. Do not guess.
        string? artifact = null;
        if (item.TryGetProperty("releaseInfo", out var releases) && releases.ValueKind == JsonValueKind.Array)
        {
            var names = releases.EnumerateArray()
                .Where(r => r.ValueKind == JsonValueKind.Object &&
                    r.TryGetProperty("appId", out _) &&
                    (!r.TryGetProperty("platform", out var platforms) ||
                     (platforms.ValueKind == JsonValueKind.Array &&
                      platforms.EnumerateArray().Any(p => p.GetString() == "Windows"))))
                .Select(r => r.GetProperty("appId").GetString()).Distinct().ToList();
            if (names.Count == 1) artifact = names[0];
        }

        return new CatalogParseResult(new CatalogItem(id, title, ns, artifact, storeSlug), false);
    }

    private sealed record JournalEntry(
        string InstallationId,
        string? ItemId,
        string? Namespace,
        string? ArtifactId,
        string? MainArtifactId,
        string? ParentInstallationId,
        string? Platform,
        string? Directory,
        string? LaunchExecutable,
        bool Complete,
        bool IsFab,
        DateTimeOffset? WrittenAt,
        int LineOrder);

    private sealed record JournalRead(List<JournalEntry> Entries, List<string> Warnings);

    private static JournalRead ReadInstallationsJournal(FileInfo file)
    {
        var latestById = new Dictionary<string, JournalEntry>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        int lineOrder = 0;

        foreach (var rawLine in File.ReadLines(file.FullName))
        {
            lineOrder++;
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            try
            {
                using var doc = JsonDocument.Parse(rawLine);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    warnings.Add($"Malformed entry in {file.Name} line {lineOrder}.");
                    continue;
                }

                string? Field(string key) =>
                    root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString() : null;

                var installId = Field("installationId");
                if (string.IsNullOrWhiteSpace(installId))
                {
                    if (!root.TryGetProperty("version", out _))
                        warnings.Add($"Missing installationId in {file.Name} line {lineOrder}.");
                    continue;
                }

                bool complete = root.TryGetProperty("complete", out var cProp) && cProp.ValueKind == JsonValueKind.True;
                bool isFab = root.TryGetProperty("isFab", out var fabProp) && fabProp.ValueKind == JsonValueKind.True;
                DateTimeOffset? writtenAt = null;
                var writtenStr = Field("writtenAt");
                if (writtenStr != null && DateTimeOffset.TryParse(writtenStr, out var parsedDate))
                    writtenAt = parsedDate;

                var entry = new JournalEntry(
                    installId,
                    Field("itemId"),
                    Field("namespace"),
                    Field("artifactId"),
                    Field("mainArtifactId"),
                    Field("parentInstallationId"),
                    Field("platform"),
                    Field("dir"),
                    Field("launchExecutable"),
                    complete,
                    isFab,
                    writtenAt,
                    lineOrder);

                if (!latestById.TryGetValue(installId, out var existing) || IsNewer(entry, existing))
                    latestById[installId] = entry;
            }
            catch (JsonException ex)
            {
                warnings.Add($"Cannot parse {file.Name} line {lineOrder}: {ex.Message}");
            }
        }

        var entries = latestById.Values
            .Where(e => !e.IsFab &&
                string.IsNullOrWhiteSpace(e.ParentInstallationId) &&
                (string.IsNullOrWhiteSpace(e.MainArtifactId) ||
                 string.Equals(e.MainArtifactId, e.ArtifactId, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(e.Platform) ||
                 string.Equals(e.Platform, "Windows", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        return new JournalRead(entries, warnings);
    }

    private static bool IsNewer(JournalEntry candidate, JournalEntry existing)
    {
        if (candidate.WrittenAt.HasValue && existing.WrittenAt.HasValue)
        {
            var cmp = candidate.WrittenAt.Value.CompareTo(existing.WrittenAt.Value);
            if (cmp != 0) return cmp > 0;
        }
        return candidate.LineOrder > existing.LineOrder;
    }

    internal static IReadOnlyList<string> GetDefaultEglv2Paths()
    {
        var paths = new List<string>();
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Epic Games\EpicGamesLauncher");
            if (key?.GetValue("AppDataPath") is string appDataPath &&
                !string.IsNullOrWhiteSpace(appDataPath) &&
                Path.IsPathFullyQualified(appDataPath))
            {
                paths.Add(appDataPath);
            }
        }
        catch { }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            paths.Add(Path.Combine(localAppData, "com.epicgames.eglv2"));

        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private sealed record Manifest(string Id, string Title, string Directory, string Executable,
        string? Namespace, string? Artifact);

    private static Manifest? ReadManifest(FileInfo file)
    {
        using var stream = file.OpenRead();
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        string? Field(string key) => root.TryGetProperty(key, out var value) ? value.GetString() : null;
        var title = Field("DisplayName");
        var directory = Field("InstallLocation");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(directory))
            throw new InvalidDataException("Missing title or installation path.");
        if (IsExcludedTitle(title) ||
            Field("TechnicalType")?.Contains("plugins/engine", StringComparison.OrdinalIgnoreCase) == true ||
            (root.TryGetProperty("CompatibleApps", out var apps) && apps.ValueKind == JsonValueKind.Array &&
             apps.EnumerateArray().Any(a => a.GetString()?.StartsWith("UE_", StringComparison.OrdinalIgnoreCase) == true)))
            return null;
        if (root.TryGetProperty("AppCategories", out var categories) && categories.ValueKind == JsonValueKind.Array)
        {
            var values = categories.EnumerateArray().Select(c => c.GetString()).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if ((values.Contains("addons") && !values.Contains("addons/launchable")) ||
                values.Any(a => a.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
                    a.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase))) return null;
        }
        var exe = Field("LaunchExecutable");
        if (string.IsNullOrWhiteSpace(exe) || !Path.IsPathFullyQualified(directory) || Path.IsPathRooted(exe) ||
            !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Missing or invalid launch path.");
        var path = Path.GetFullPath(exe, directory);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Launch path outside installation.");
        if (root.TryGetProperty("bIsIncompleteInstall", out var incomplete) && incomplete.ValueKind == JsonValueKind.True)
            throw new InvalidDataException("Installation incomplete. Confirm on a later scan.");
        var id = Field("CatalogItemId");
        return new Manifest(string.IsNullOrWhiteSpace(id) ? "path:" + directory : id, title, directory,
            path, Field("CatalogNamespace"), Field("AppName"));
    }

    private static void SetInstaller(DetectedGame game, string? sandbox, string? artifact, string? slug)
    {
        if (LauncherActions.ValidId(sandbox) && LauncherActions.ValidId(game.SourceId) && LauncherActions.ValidId(artifact))
            LauncherActions.SetProtocol(game, $"com.epicgames.launcher://apps/{sandbox}%3A{game.SourceId}%3A{artifact}?action=installer");
        else if (LauncherActions.ValidId(slug))
            LauncherActions.SetProtocol(game, $"com.epicgames.launcher://store/product/{slug}");
    }

    private static bool IsExcludedTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        foreach (var pattern in ExcludedTitlePatterns)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(title, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves the installed Epic Games launcher executable path,
    /// checking protocol handler registry, standard installation locations, and explorer.exe fallback.
    /// </summary>
    public static string GetEpicLauncherPath()
    {
        foreach (var (root, subKey) in new[]
        {
            (Microsoft.Win32.Registry.ClassesRoot, @"com.epicgames.launcher\shell\open\command"),
            (Microsoft.Win32.Registry.CurrentUser, @"Software\Classes\com.epicgames.launcher\shell\open\command")
        })
        {
            try
            {
                using var key = root.OpenSubKey(subKey);
                if (key?.GetValue(null) is string command && !string.IsNullOrWhiteSpace(command))
                {
                    var match = System.Text.RegularExpressions.Regex.Match(command, "\"([^\"]+)\"");
                    if (match.Success && File.Exists(match.Groups[1].Value))
                    {
                        return match.Groups[1].Value;
                    }
                }
            }
            catch { }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultPaths = new[]
        {
            Path.Combine(localAppData, "Epic Games", "Launcher", "EpicGamesLauncher.exe"),
            @"C:\Program Files\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe",
            @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe",
            @"C:\Program Files\Epic Games\Launcher\Portal\Binaries\Win32\EpicGamesLauncher.exe",
            @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win32\EpicGamesLauncher.exe",
            @"C:\Program Files\Epic Games\Launcher\Engine\Binaries\Win64\EpicGamesLauncher.exe",
            @"C:\Program Files (x86)\Epic Games\Launcher\Engine\Binaries\Win64\EpicGamesLauncher.exe",
        };

        foreach (var path in defaultPaths)
        {
            if (File.Exists(path)) return path;
        }

        var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (File.Exists(explorerPath)) return explorerPath;

        return "explorer.exe";
    }
}
