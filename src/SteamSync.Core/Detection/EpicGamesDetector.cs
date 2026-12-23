using System.Text.Json;
using SteamSync.Core.Models;

namespace SteamSync.Core.Detection;

/// <summary>
/// Reads Epic Games Store manifests from ProgramData to detect installed games,
/// and reads the Epic Games launcher catalog cache for owned (but uninstalled) games.
/// Epic stores .item manifest files in: C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests\
/// Epic stores catalog cache in: C:\ProgramData\Epic\EpicGamesLauncher\Data\Catalog\catcache.bin
/// </summary>
public class EpicGamesDetector : DetectorStatus, IGameDetector
{
    public string Name => "Epic Games";
    public string PlatformId => "Epic";

    private static readonly string ManifestsPath = Path.Combine(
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

    public EpicGamesDetector(bool includeUninstalled = true, string? dataPath = null)
    {
        _includeUninstalled = includeUninstalled;
        _manifestsPath = dataPath == null ? ManifestsPath : Path.Combine(dataPath, "Manifests");
        _catalogPath = dataPath == null ? CatalogCachePath : Path.Combine(dataPath, "Catalog", "catcache.bin");
    }

    public async Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
    {
        StartScan(cancellationToken);
        var gamesMap = new Dictionary<string, DetectedGame>(StringComparer.OrdinalIgnoreCase);

        // 1. Scan for installed games using manifests
        try
        {
            if (Directory.Exists(_manifestsPath))
            {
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

        // 2. Scan catalog cache for all owned games
        if (_includeUninstalled && File.Exists(_catalogPath))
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

                        var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                        var title = item.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;
                        var ns = item.TryGetProperty("namespace", out var nsProp) ? nsProp.GetString() : "";

                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
                            continue;

                        if (!string.IsNullOrEmpty(ns) && ExcludedNamespaces.Contains(ns))
                            continue;

                        // Skip if already added as an installed game
                        if (gamesMap.ContainsKey(id))
                            continue;

                        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (item.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var cat in cats.EnumerateArray())
                            {
                                if (cat.TryGetProperty("path", out var pathProp))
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
                            continue;

                        // Reject excluded non-game categories
                        if (categories.Any(c => ExcludedCategories.Contains(c) || 
                                                c.StartsWith("engines/", StringComparison.OrdinalIgnoreCase) || 
                                                c.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase) || 
                                                c.StartsWith("projects/", StringComparison.OrdinalIgnoreCase) || 
                                                c.StartsWith("asset-format/", StringComparison.OrdinalIgnoreCase)))
                            continue;

                        // Filter unlaunchable addons / DLCs
                        bool isAddon = categories.Contains("addons") || categories.Contains("addons/durable");
                        bool isLaunchableAddon = categories.Contains("addons/launchable");
                        if (isAddon && !isLaunchableAddon)
                            continue;

                        // Check mainGameItem (if it points to another main game item, it's a DLC)
                        if (item.TryGetProperty("mainGameItem", out var mainGameProp) && !isLaunchableAddon)
                        {
                            if (mainGameProp.ValueKind == JsonValueKind.Object && mainGameProp.TryGetProperty("id", out var mgId))
                            {
                                var mgIdStr = mgId.GetString();
                                if (!string.IsNullOrWhiteSpace(mgIdStr))
                                    continue;
                            }
                        }

                        if (IsExcludedTitle(title))
                            continue;

                        string? storeSlug = null;
                        if (item.TryGetProperty("customAttributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
                        {
                            if (attrs.TryGetProperty("com.epicgames.app.productSlug", out var attr))
                            {
                                var val = attr.TryGetProperty("value", out var v) ? v.GetString() : null;
                                if (!string.IsNullOrEmpty(val))
                                {
                                    storeSlug = val.Replace("/home", "").Split('/')[0];
                                }
                            }
                        }

                        var game = new DetectedGame
                        {
                            Title = title,
                            SourceId = id,
                            Platform = PlatformId,
                            IsOwned = true
                        };
                        // Multiple artifacts can denote editions or different platforms. Do not guess.
                        string? artifact = null;
                        if (item.TryGetProperty("releaseInfo", out var releases) && releases.ValueKind == JsonValueKind.Array)
                        {
                            var names = releases.EnumerateArray()
                                .Where(r => r.TryGetProperty("appId", out _) &&
                                    (!r.TryGetProperty("platform", out var platforms) ||
                                     platforms.EnumerateArray().Any(p => p.GetString() == "Windows")))
                                .Select(r => r.GetProperty("appId").GetString()).Distinct().ToList();
                            if (names.Count == 1) artifact = names[0];
                        }
                        SetInstaller(game, ns, artifact, storeSlug);
                        gamesMap[id] = game;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn($"Error reading catalog cache: {ex.Message}");
            }
        }

        return gamesMap.Values.ToList();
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
        try
        {
            using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"com.epicgames.launcher\shell\open\command");
            if (key != null)
            {
                var command = key.GetValue(null) as string;
                if (!string.IsNullOrWhiteSpace(command))
                {
                    var match = System.Text.RegularExpressions.Regex.Match(command, "\"([^\"]+)\"");
                    if (match.Success && File.Exists(match.Groups[1].Value))
                    {
                        return match.Groups[1].Value;
                    }
                }
            }
        }
        catch { }

        var defaultPaths = new[]
        {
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
