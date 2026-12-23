using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.Core.Utilities;

namespace SteamSync.Core.Detection;

/// <summary>
/// Heuristic scanner for standalone/DRM-free/pirated games in custom directories.
/// Applies an expanded blacklist, reads .exe metadata for title extraction,
/// and falls back to regex-sanitized folder names for SteamGridDB matching.
/// </summary>
public class CustomFolderScanner : DetectorStatus, IGameDetector
{
    public string Name => "Custom Folders";
    public string PlatformId => "Custom";

    private readonly List<string> _scanDirectories;
    private readonly SyncLogger _logger;

    /// <summary>
    /// Executables that should never be treated as game launchers.
    /// Includes installers, uninstallers, crash handlers, engine tools,
    /// redistributable installers, and scene/crack utilities.
    /// </summary>
    private static readonly HashSet<string> BlacklistedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Uninstallers
        "unins000.exe", "unins001.exe", "uninstall.exe", "uninst.exe",

        // DirectX / Redistributable installers
        "dxsetup.exe", "dxwebsetup.exe", "vcredist_x86.exe", "vcredist_x64.exe",
        "vc_redist.x86.exe", "vc_redist.x64.exe", "dotnetfx35.exe",
        "oalinst.exe", "physxloader.exe",

        // Engine crash handlers
        "unitycrashhandler64.exe", "unitycrashhandler32.exe",
        "crashreporter.exe", "crashhandler.exe", "crashpad_handler.exe",
        "ue4prereqsetup_x64.exe", "unrealcefsubprocess.exe",

        // Scene/crack tools
        "steamclient_loader.exe", "steamclientloader.exe",
        "goldberg_emulator.exe", "creaminstaller.exe",
        "crackinit.exe", "codex.exe", "codex64dll.exe",

        // Launchers/updaters that aren't the game
        "launcher.exe", "updater.exe", "update.exe", "patcher.exe",
        "gameoverlayui.exe", "bootstrapper.exe",

        // Common support files
        "report.exe", "bugreport.exe", "sendbug.exe",
        "7z.exe", "7za.exe",
        "bb-probe.exe", "bb-gpu-capabilities.exe",
    };

    /// <summary>Patterns that indicate a file is likely NOT the main game executable.</summary>
    private static readonly string[] BlacklistedPatterns =
    {
        "setup", "install", "redist", "dotnet", "vcrun",
        "directx", "support", "tools", "editor", "server",
        "dedicated", "benchmark", "config", "settings",
    };

    public CustomFolderScanner(IEnumerable<string> scanDirectories, SyncLogger? logger = null)
    {
        _scanDirectories = scanDirectories.ToList();
        _logger = logger ?? new SyncLogger();
    }

    internal HashSet<string> CompletedRoots { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> IncompleteRoots { get; } = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Counts
    {
        public int Files, Directories, Executables;
    }

    public async Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
    {
        StartScan(cancellationToken);
        CompletedRoots.Clear();
        IncompleteRoots.Clear();
        var games = new List<DetectedGame>();
        foreach (var root in _scanDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            int warningsBefore = Warnings.Count;
            var counts = new Counts();
            var watch = Stopwatch.StartNew();
            var candidates = new List<(DirectoryInfo Directory, FileInfo File)>();
            try
            {
                foreach (var directory in new DirectoryInfo(scope).EnumerateDirectories())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    var started = watch.ElapsedMilliseconds;
                    try
                    {
                        var best = FindExecutable(directory, 4, counts, cancellationToken);
                        if (best != null) candidates.Add((directory, best));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        Warn($"Cannot scan {directory.FullName}: {ex.Message}");
                    }
                    var elapsed = watch.ElapsedMilliseconds - started;
                    if (elapsed >= 250) _logger.Log("Scanner", $"Traversal {elapsed}ms for {directory.FullName}");
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Warn($"Cannot scan {scope}: {ex.Message}");
            }

            var traversal = watch.ElapsedMilliseconds;
            var results = new (DetectedGame? Game, string? Warning)[candidates.Count];
            // Only read metadata for the winning executable. Keep cold reads bounded and merge in order.
            await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Count),
                new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancellationToken }, (i, token) =>
            {
                token.ThrowIfCancellationRequested();
                var (directory, best) = candidates[i];
                var started = watch.ElapsedMilliseconds;
                try
                {
                    string? ReadMetadata() => ExecutableMetadataReader.GetGameTitle(best.FullName);
                    var exeTitle = Cache == null ? ReadMetadata() : Cache.Read(best, ReadMetadata);
                    var folderTitle = TitleSanitizer.Sanitize(directory.Name);
                    var title = SelectBestGameTitle(folderTitle, exeTitle, directory.Name, best.FullName, out _);
                    if (string.IsNullOrWhiteSpace(title))
                        results[i].Warning = $"Cannot identify {directory.FullName}";
                    else
                        results[i].Game = new DetectedGame
                        {
                            Title = title, SourceTitle = title, SourceScope = scope, SourceId = directory.FullName,
                            Platform = PlatformId, IsOwned = true, IsInstalled = true,
                            ExePath = best.FullName, StartDir = best.DirectoryName
                        };
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    results[i].Warning = $"Cannot read {best.FullName}: {ex.Message}";
                }
                var elapsed = watch.ElapsedMilliseconds - started;
                if (elapsed >= 250) _logger.Log("Scanner", $"Metadata {elapsed}ms for {best.FullName}");
                return ValueTask.CompletedTask;
            });
            foreach (var (game, warning) in results)
            {
                if (game != null) games.Add(game);
                if (warning != null) Warn(warning);
            }
            if (Warnings.Count == warningsBefore) CompletedRoots.Add(scope);
            else IncompleteRoots.Add(scope);
            _logger.Log("Scanner", $"{scope} | {counts.Directories} directories, {counts.Files} files, " +
                $"{counts.Executables} executables, traversal {traversal}ms, metadata {watch.ElapsedMilliseconds - traversal}ms, " +
                $"{results.Count(r => r.Game != null)} games, {Warnings.Count - warningsBefore} warnings.");
        }
        return games;
    }

    private static readonly HashSet<string> SkipSubdirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "StreamingAssets", "Saved", "Intermediate",
        "ShaderCache", "DerivedDataCache", ".git", ".vs",
    };

    private static bool ShouldSkipSubdirectory(string dirName)
    {
        if (dirName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
            return true;
        return SkipSubdirectoryNames.Contains(dirName);
    }

    // DirectoryInfo supplies file sizes from the enumeration. Avoid a second stat, a full list
    // and a sort for every directory. Ordinal tie-breaking keeps repeated scans deterministic.
    private static FileInfo? FindExecutable(DirectoryInfo directory, int depth, Counts counts, CancellationToken token)
    {
        FileInfo? best = null;
        counts.Directories++;
        var entries = new FileSystemEnumerable<FileSystemInfo>(directory.FullName,
            (ref FileSystemEntry entry) => entry.ToFileSystemInfo(),
            new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                token.ThrowIfCancellationRequested();
                if (entry.IsDirectory) return depth > 0;
                counts.Files++;
                if (!entry.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
                counts.Executables++;
                return true;
            }
        };
        foreach (var entry in entries)
        {
            FileInfo? candidate = entry switch
            {
                DirectoryInfo child when !ShouldSkipSubdirectory(child.Name) =>
                    FindExecutable(child, depth - 1, counts, token),
                FileInfo file when !IsBlacklistedExecutable(file.Name) => file,
                _ => null
            };
            if (candidate == null) continue;
            if (best == null || candidate.Length > best.Length ||
                (candidate.Length == best.Length && string.CompareOrdinal(candidate.FullName, best.FullName) < 0))
                best = candidate;
        }
        return best;
    }

    /// <summary>
    /// Checks if an executable filename is in the blacklist.
    /// Public so other detectors can reuse this filter.
    /// </summary>
    public static bool IsBlacklistedExecutable(string fileName)
    {
        if (BlacklistedFileNames.Contains(fileName))
            return true;

        var lower = fileName.ToLowerInvariant();
        return BlacklistedPatterns.Any(p => lower.Contains(p));
    }

    /// <summary>
    /// Intelligently chooses between the sanitized folder name and the executable metadata.
    /// Prefers the folder name when it contains specific edition/installment subtitles
    /// that generic executable metadata (e.g. Call of Duty HQ "Call of Duty") omits.
    /// Prefers executable metadata when the folder name is an acronym, raw identifier,
    /// or generic directory name.
    /// </summary>
    public static string SelectBestGameTitle(
        string? folderTitle,
        string? exeTitle,
        string? folderName,
        string bestExe,
        out string logReason)
    {
        if (string.IsNullOrWhiteSpace(exeTitle))
        {
            logReason = $"Title from folder name: '{folderName}' → sanitized: '{folderTitle}'";
            return folderTitle ?? Path.GetFileNameWithoutExtension(bestExe);
        }

        if (string.IsNullOrWhiteSpace(folderTitle))
        {
            logReason = $"Title from exe metadata: '{exeTitle}'";
            return exeTitle;
        }

        // Check if exeTitle is a known umbrella/launcher name (e.g. "Call of Duty", "Battlefield")
        if (IsUmbrellaOrLauncherTitle(exeTitle))
        {
            if (!IsUmbrellaOrLauncherTitle(folderTitle))
            {
                logReason = $"Title chosen from folder name: '{folderTitle}' (exe metadata '{exeTitle}' is a generic franchise/launcher umbrella)";
                return folderTitle;
            }
        }

        var normFolder = NormalizeForComparison(folderTitle);
        var normExe = NormalizeForComparison(exeTitle);

        if (normFolder.Equals(normExe, StringComparison.OrdinalIgnoreCase))
        {
            logReason = $"Title from exe metadata: '{exeTitle}'";
            return exeTitle;
        }

        // Folder title is a superset of exe title (e.g. "Call of Duty Modern Warfare 4" vs "Call of Duty",
        // or "The Blood of Dawnwalker" vs "Dawnwalker")
        if (normFolder.Contains(normExe, StringComparison.OrdinalIgnoreCase) && normFolder.Length > normExe.Length)
        {
            logReason = $"Title chosen from folder name: '{folderTitle}' (more specific than exe metadata '{exeTitle}')";
            return folderTitle;
        }

        // Check if folder name is an acronym or raw id (e.g. CP2077, TW3, 1091500)
        if (IsAcronymOrRawIdentifier(folderTitle))
        {
            logReason = $"Title from exe metadata: '{exeTitle}' (folder name '{folderTitle}' is abbreviated/generic)";
            return exeTitle;
        }

        // Default: prefer exe metadata as it's official metadata embedded in the binary
        logReason = $"Title from exe metadata: '{exeTitle}'";
        return exeTitle;
    }

    private static bool IsUmbrellaOrLauncherTitle(string title)
    {
        var umbrellas = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Call of Duty",
            "Call of Duty HQ",
            "Battlefield",
            "Halo",
            "Launcher",
            "Game",
            "Application",
        };
        return umbrellas.Contains(title.Trim());
    }

    private static string NormalizeForComparison(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var sb = new StringBuilder();
        foreach (var ch in input)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static bool IsAcronymOrRawIdentifier(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return true;

        var trimmed = title.Trim();

        // Numeric string like Steam AppId (e.g. "1091500")
        if (trimmed.All(char.IsDigit))
            return true;

        var genericFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Game", "Games", "Release", "Binaries", "Win64", "Win32", "bin",
            "Standalone", "Installed", "Default", "Crack",
        };
        if (genericFolderNames.Contains(trimmed))
            return true;

        // Short token without spaces (length <= 6) with digits or all uppercase
        if (!trimmed.Contains(' ') && trimmed.Length <= 6)
        {
            if (trimmed.All(c => char.IsUpper(c) || char.IsDigit(c)) && (trimmed.Any(char.IsDigit) || trimmed.Length <= 5))
                return true; // e.g. CP2077, TW3, GTAV, COD
        }

        return false;
    }
}
