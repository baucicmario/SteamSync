namespace SteamSync.Core.Models;

/// <summary>
/// Application settings persisted as JSON in %AppData%\SteamSync\settings.json.
/// </summary>
public class AppSettings
{
    /// <summary>SteamGridDB API key (Bearer token).</summary>
    public string SteamGridDbApiKey { get; set; } = string.Empty;
    public bool SteamGridDbSetupDismissed { get; set; }
    public string? OwnedDebuggerMarkerId { get; set; }
    public bool? LiveArtworkEnabled { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UseLiveArtwork => LiveArtworkEnabled ??
        (Environment.GetEnvironmentVariable("STEAMSYNC_LIVE_ARTWORK") == "1");

    public bool AutoSyncEnabled { get; set; }
    public int AutoSyncMinutes { get; set; } = 15;

    /// <summary>Default launcher preference order from highest to lowest priority.</summary>
    public static readonly string[] DefaultLauncherPriority =
    [
        "GOG", "Ubisoft", "EA", "BattleNet", "Rockstar", "Epic", "Xbox"
    ];

    /// <summary>Whether automatic selection prefers only the highest-priority launcher for duplicate titles.</summary>
    public bool PrioritiseLaunchers { get; set; } = true;

    /// <summary>Ordered launcher platform IDs from highest to lowest priority.</summary>
    public List<string> LauncherPriority { get; set; } = [.. DefaultLauncherPriority];

    /// <summary>Whether to include uninstalled games with black and white artwork.</summary>
    public bool IncludeUninstalledGames { get; set; }
    /// <summary>Whether to push uninstalled non-Steam shortcuts to the bottom of Steam's alphabetical list via sortas.</summary>
    public bool SortUninstalledLast { get; set; } = true;
    /// <summary>Whether to automatically check GitHub Releases for app updates.</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    public bool ShowMatchReviewPrompt { get; set; } = true;

    /// <summary>Returns a complete, duplicate-free launcher priority list preserving configured ordering.</summary>
    public static List<string> NormalizeLauncherPriority(IEnumerable<string>? configured)
    {
        var result = new List<string>(DefaultLauncherPriority.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (configured != null)
        {
            foreach (var entry in configured)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var canonical = DefaultLauncherPriority.FirstOrDefault(
                    id => string.Equals(id, entry.Trim(), StringComparison.OrdinalIgnoreCase));
                if (canonical != null && seen.Add(canonical)) result.Add(canonical);
            }
        }
        foreach (var id in DefaultLauncherPriority)
        {
            if (seen.Add(id)) result.Add(id);
        }
        return result;
    }

    /// <summary>Null is an unconfigured profile selection. An empty list means no targets.</summary>
    public List<string>? SelectedProfiles { get; set; }

    /// <summary>Custom directories to scan for standalone/DRM-free games.</summary>
    public List<string> CustomScanDirectories { get; set; } = new();

    /// <summary>Whether to auto-detect Epic Games installations.</summary>
    public bool DetectEpic { get; set; } = true;

    /// <summary>Whether to auto-detect GOG Galaxy installations.</summary>
    public bool DetectGog { get; set; } = true;

    /// <summary>Whether to auto-detect Ubisoft Connect installations.</summary>
    public bool DetectUbisoft { get; set; } = true;

    /// <summary>Whether to auto-detect EA App installations.</summary>
    public bool DetectEa { get; set; } = true;

    /// <summary>Whether to auto-detect Battle.net installations.</summary>
    public bool DetectBattleNet { get; set; } = true;

    /// <summary>Whether to auto-detect Rockstar Games Launcher installations.</summary>
    public bool DetectRockstar { get; set; } = true;

    /// <summary>Whether to auto-detect Xbox / Windows Store games (installed only).</summary>
    public bool DetectXbox { get; set; } = true;

    /// <summary>Steam installation directory (auto-detected if empty).</summary>
    public string? SteamInstallPath { get; set; }

    /// <summary>Gets the app data directory for SteamSync.</summary>
    public static string GetAppDataDirectory()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SteamSync");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Gets the full path to the settings file.</summary>
    public static string GetSettingsFilePath()
        => Path.Combine(GetAppDataDirectory(), "settings.json");

    /// <summary>Gets the full path to the SQLite database.</summary>
    public static string GetDatabaseFilePath()
        => Path.Combine(GetAppDataDirectory(), "steamsync.db");

    /// <summary>Gets the directory for caching modified uninstalled game artwork.</summary>
    public static string GetUninstalledImagesCacheDirectory()
    {
        var path = Path.Combine(GetAppDataDirectory(), "Cache", "UninstalledImages");
        Directory.CreateDirectory(path);
        return path;
    }
}
