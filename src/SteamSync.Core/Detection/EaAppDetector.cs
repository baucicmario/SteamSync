using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using SteamSync.Core.Models;
using SteamSync.Core.Utilities;

namespace SteamSync.Core.Detection;

/// <summary>
/// Detects EA App and Origin games strictly offline using Windows registry entries,
/// EA Desktop and Origin local content manifests, InstallerData XML manifests, and EA license files.
/// Supports detecting both installed games and uninstalled owned games.
/// </summary>
public class EaAppDetector : DetectorStatus, IGameDetector
{
    public string Name => "EA App";
    public string PlatformId => "EA";

    internal static readonly string[] ManifestSearchPaths = new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EA Desktop", "InstallData"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Electronic Arts", "EA Desktop", "InstallData"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Origin", "LocalContent"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Origin", "LocalContent"),
    };

    private static readonly string LicensesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Electronic Arts", "EA Services", "License");

    private static readonly string EaDesktopAppData = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Electronic Arts", "EA Desktop");

    private static readonly string[] LogSearchPaths = new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Electronic Arts", "EA Desktop", "Logs", "EADesktopVerbose.log"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Electronic Arts", "EA Desktop", "Logs", "EADesktop.log"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EA Desktop", "Logs", "EABackgroundServiceVerbose.log"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EA Desktop", "Logs", "EABackgroundService.log"),
    };

    private readonly bool _includeUninstalled;

    private readonly string? _dataPath;

    public EaAppDetector(bool includeUninstalled = true, string? dataPath = null)
    {
        _includeUninstalled = includeUninstalled;
        _dataPath = dataPath;
    }

    public async Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
    {
        StartScan(cancellationToken);
        var gamesMap = new Dictionary<string, DetectedGame>(StringComparer.OrdinalIgnoreCase);

        // 1. Scan Windows Registry for EA / Origin games (installed & uninstalled)
        if (_dataPath == null) ScanRegistry(gamesMap, cancellationToken);

        // 2. Scan EA Desktop (.json) and Origin (.mfst) manifests
        ScanManifests(gamesMap, cancellationToken);

        // 3. Scan installerdata.xml across EA install directories & configured library
        if (_dataPath == null) await ScanInstallerDataXmlAsync(gamesMap, cancellationToken);

        if (_includeUninstalled)
        {
            if (_dataPath == null) await ScanLocalLogsAsync(gamesMap, cancellationToken);
            ScanLicenseFiles(gamesMap, cancellationToken);
        }

        // Registry keys can just be a display name. Prefer exact product metadata for the same file.
        var identified = gamesMap.Values.Where(g => g.IsInstalled && LauncherActions.IsEaId(g.SourceId))
            .Select(g => g.ExePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = gamesMap.Values.Where(g => !g.SourceId.StartsWith("path:", StringComparison.OrdinalIgnoreCase)
            || !identified.Contains(g.ExePath));
        if (!_includeUninstalled)
        {
            result = result.Where(g => g.IsInstalled);
        }

        return result.ToList();
    }

    // A missing path on a readable local volume is often left behind by an uninstaller.
    // Avoid Directory.Exists here because it also returns false for access and device errors.
    internal bool CheckRegistryInstall(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            if (Path.IsPathFullyQualified(directory) && File.GetAttributes(directory).HasFlag(FileAttributes.Directory))
                return true;
        }
        catch (IOException ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            try
            {
                var volume = new DriveInfo(Path.GetPathRoot(directory)!);
                if (volume.DriveType == DriveType.Fixed && volume.IsReady && !IsRedirected(directory))
                {
                    Notice($"Ignoring missing EA registry path: {directory}");
                    return false;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Warn($"Cannot verify EA registry path {directory}: {ex.Message}");
            return false;
        }
        Warn($"Unavailable EA registry path: {directory}");
        return false;
    }

    private static bool IsRedirected(string directory)
    {
        var parent = new DirectoryInfo(directory).Parent;
        while (parent != null)
        {
            try
            {
                if (File.GetAttributes(parent.FullName).HasFlag(FileAttributes.ReparsePoint)) return true;
            }
            catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            parent = parent.Parent;
        }
        return false;
    }

    private void ScanRegistry(Dictionary<string, DetectedGame> gamesMap, CancellationToken cancellationToken)
    {
        var originRegPaths = new[]
        {
            @"SOFTWARE\WOW6432Node\Origin Games",
            @"SOFTWARE\Origin Games"
        };

        foreach (var regPath in originRegPaths)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(regPath);
                if (key == null) continue;

                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        using var gameKey = key.OpenSubKey(subKeyName);
                        if (gameKey == null) { Warn($"Missing registry key {subKeyName}"); continue; }

                        var displayName = gameKey.GetValue("DisplayName") as string;
                        var installDir = (gameKey.GetValue("InstallDir") as string)
                                         ?? (gameKey.GetValue("path") as string);

                        if (string.IsNullOrWhiteSpace(displayName))
                            displayName = subKeyName;

                        var title = TitleSanitizer.Sanitize(displayName);
                        if (string.IsNullOrWhiteSpace(title)) continue;

                        bool isInstalled = CheckRegistryInstall(installDir);
                        var exePath = isInstalled ? FindMainExecutable(installDir!) : null;

                        AddOrUpdateGame(gamesMap, subKeyName, title, installDir, exePath, isInstalled);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Warn($"Error reading registry subkey {subKeyName}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn($"Error reading registry path {regPath}: {ex.Message}");
            }
        }

        var eaRegPaths = new[]
        {
            @"SOFTWARE\WOW6432Node\Electronic Arts",
            @"SOFTWARE\Electronic Arts",
            @"SOFTWARE\WOW6432Node\EA Games",
            @"SOFTWARE\EA Games"
        };

        var ignoredSubKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "EA Core", "EA Desktop", "EADM", "EA Services", "Electronic Arts", "EA Games"
        };

        foreach (var regPath in eaRegPaths)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(regPath);
                if (key == null) continue;

                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ignoredSubKeys.Contains(subKeyName)) continue;

                    try
                    {
                        using var gameKey = key.OpenSubKey(subKeyName);
                        if (gameKey == null) { Warn($"Missing registry key {subKeyName}"); continue; }

                        var displayName = (gameKey.GetValue("DisplayName") as string)
                                          ?? (gameKey.GetValue("Title") as string)
                                          ?? subKeyName;

                        var installDir = (gameKey.GetValue("Install Dir") as string)
                                         ?? (gameKey.GetValue("InstallDir") as string)
                                         ?? (gameKey.GetValue("path") as string);

                        var title = TitleSanitizer.Sanitize(displayName);
                        if (string.IsNullOrWhiteSpace(title)) continue;

                        bool isInstalled = CheckRegistryInstall(installDir);
                        var exePath = isInstalled ? FindMainExecutable(installDir!) : null;

                        AddOrUpdateGame(gamesMap, subKeyName, title, installDir, exePath, isInstalled);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Warn($"Error reading EA subkey {subKeyName}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn($"Error reading EA registry path {regPath}: {ex.Message}");
            }
        }
    }

    private sealed record LocalManifest(string Id, string Title, string? Directory, bool Downloading);

    private static LocalManifest ReadLocalManifest(FileInfo file)
    {
        if (file.Extension.Equals(".mfst", StringComparison.OrdinalIgnoreCase))
            return ParseOriginMfst(File.ReadAllText(file.FullName), Path.GetFileNameWithoutExtension(file.Name));

        using var stream = file.OpenRead();
        using var doc = JsonDocument.Parse(stream);
        string? Field(string key) => doc.RootElement.TryGetProperty(key, out var value) ? value.GetString() : null;
        var title = Field("displayName") ?? Field("DiplayName") ?? Field("title");
        var id = Field("offerId") ?? Field("contentId") ?? Field("softwareId") ?? Path.GetFileNameWithoutExtension(file.Name);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("Missing product title or ID.");
        return new(id, title, Field("baseInstallPath") ?? Field("installPath"), false);
    }

    private void ScanManifests(Dictionary<string, DetectedGame> gamesMap, CancellationToken cancellationToken)
    {
        foreach (var basePath in _dataPath == null ? ManifestSearchPaths : new[] { Path.Combine(_dataPath, "InstallData") })
        {
            if (!Directory.Exists(basePath)) continue;
            try
            {
                foreach (var file in new DirectoryInfo(basePath).EnumerateFiles("*", RecursiveFiles))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                        !file.Extension.Equals(".mfst", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var manifest = Cache == null ? ReadLocalManifest(file) : Cache.Read(file, () => ReadLocalManifest(file));
                        var title = TitleSanitizer.Sanitize(manifest.Title);
                        var id = EaContentIdResolver.ProductId(manifest.Id);
                        if (manifest.Downloading && LauncherActions.IsEaId(id))
                        {
                            if (!gamesMap.TryGetValue(id, out var existing) || !existing.IsInstalled)
                            {
                                AddOrUpdateGame(gamesMap, id, title, null, null, false);
                                if (gamesMap.TryGetValue(id, out var pending)) pending.IsInstalling = true;
                            }
                            continue;
                        }
                        bool installed = CheckInstall(manifest.Directory);
                        var exe = installed ? FindMainExecutable(manifest.Directory!) : null;
                        AddOrUpdateGame(gamesMap, id, title, manifest.Directory, exe, installed);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Warn($"Cannot parse {file.Name}: {ex.Message}");
                    }
                }
                InventoryRead = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Warn($"Cannot enumerate EA manifests in {basePath}: {ex.Message}");
            }
        }
    }

    private async Task ScanInstallerDataXmlAsync(Dictionary<string, DetectedGame> gamesMap, CancellationToken cancellationToken)
    {
        var directoriesToScan = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EA Desktop", "InstallData"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EA Games"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Origin Games"),
        };

        // Extract configured EA download directory from user_*.ini if present
        if (Directory.Exists(EaDesktopAppData))
        {
            try
            {
                foreach (var iniFile in Directory.GetFiles(EaDesktopAppData, "user_*.ini"))
                {
                    foreach (var line in File.ReadLines(iniFile))
                    {
                        if (line.StartsWith("user.downloadinplacedir=", StringComparison.OrdinalIgnoreCase))
                        {
                            var customDir = line.Substring("user.downloadinplacedir=".Length).Trim();
                            if (Directory.Exists(customDir) && !directoriesToScan.Contains(customDir, StringComparer.OrdinalIgnoreCase))
                            {
                                directoriesToScan.Add(customDir);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn($"Error reading EA user.ini: {ex.Message}");
            }
        }

        foreach (var dir in directoriesToScan)
        {
            if (!Directory.Exists(dir)) continue;

            try
            {
                foreach (var xmlFile in Directory.EnumerateFiles(dir, "installerdata.xml", RecursiveFiles))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        var xmlContent = await File.ReadAllTextAsync(xmlFile, cancellationToken);
                        var xdoc = XDocument.Parse(xmlContent);
                        var root = xdoc.Root;
                        if (root == null) continue;

                        var contentId = root.Element("contentIDs")?.Element("contentID")?.Value?.Trim();
                        var titles = root.Element("gameTitles")?.Elements("gameTitle").ToList();
                        
                        string? gameTitle = null;
                        if (titles != null && titles.Count > 0)
                        {
                            var enTitle = titles.FirstOrDefault(t => (string?)t.Attribute("locale") == "en_US")?.Value;
                            gameTitle = enTitle ?? titles.First().Value;
                        }

                        if (string.IsNullOrWhiteSpace(gameTitle)) continue;

                        var title = TitleSanitizer.Sanitize(gameTitle);
                        var gameDir = Directory.GetParent(xmlFile)?.Parent?.FullName;
                        bool isInstalled = CheckInstall(gameDir);
                        var exePath = isInstalled ? FindMainExecutable(gameDir!) : null;

                        var id = !string.IsNullOrWhiteSpace(contentId) ? contentId : title;
                        AddOrUpdateGame(gamesMap, id, title, gameDir, exePath, isInstalled);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Warn($"Error parsing installerdata.xml {xmlFile}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn($"Error scanning installer XML in {dir}: {ex.Message}");
            }
        }
    }

    private void ScanLicenseFiles(Dictionary<string, DetectedGame> gamesMap, CancellationToken cancellationToken)
    {
        var licenses = _dataPath == null ? LicensesPath : Path.Combine(_dataPath, "License");
        if (!Directory.Exists(licenses)) return;

        try
        {
            foreach (var dlf in Directory.EnumerateFiles(licenses, "*.dlf"))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var contentId = Path.GetFileNameWithoutExtension(dlf);
                if (string.IsNullOrWhiteSpace(contentId)) continue;

                if (gamesMap.TryGetValue(contentId, out var existing))
                {
                    existing.IsOwned = true;
                }
                else if (EaContentIdResolver.KnownLicenseTitle(contentId) is { } title)
                {
                    AddOrUpdateGame(gamesMap, contentId, title, null, null, false);
                }
                else
                {
                    Warn($"Unresolved EA license {contentId}. No unique local product mapping.");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn($"Error reading licenses: {ex.Message}");
        }
    }

    private async Task ScanLocalLogsAsync(Dictionary<string, DetectedGame> gamesMap, CancellationToken cancellationToken)
    {
        var offerSlugMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. Scan EA logs
        foreach (var logFile in LogSearchPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(logFile)) continue;

            try
            {
                using var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                string? line;
                var regex = new System.Text.RegularExpressions.Regex(@"offerId=\[([^\]]+)\]\s+slug=\[([^\]]+)\]");
                while ((line = await sr.ReadLineAsync(cancellationToken)) != null)
                {
                    var match = regex.Match(line);
                    if (match.Success)
                    {
                        var offerId = match.Groups[1].Value.Trim();
                        var slug = match.Groups[2].Value.Trim();
                        offerSlugMap[offerId] = slug;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn($"Error reading log {logFile}: {ex.Message}");
            }
        }

        // An offer ID anywhere in the browser cache is not ownership evidence. Require an offer/slug pair.
        foreach (var (offerId, slugOrId) in offerSlugMap)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsDlc(offerId, slugOrId))
                continue;

            var title = FormatSlugOrIdToTitle(slugOrId);
            if (string.IsNullOrWhiteSpace(title)) continue;

            var sanitizedTitle = TitleSanitizer.Sanitize(title);
            if (string.IsNullOrWhiteSpace(sanitizedTitle)) continue;

            // If game is not already detected from registry/manifests as installed
            AddOrUpdateGame(gamesMap, offerId, sanitizedTitle, null, null, isInstalled: false);
        }
    }

    private static bool IsDlc(string offerId, string slug)
    {
        if (offerId.StartsWith("OFB-MASS:", StringComparison.OrdinalIgnoreCase) ||
            offerId.StartsWith("OFB-DRGN:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var dlcKeywords = new[]
        {
            "-pack", "-dlc", "-armor", "-bundle", "-season-pass", "-expansion",
            "-deluxe-content", "-upgrade", "-content", "-kit", "-addon", "-bonus",
            "-multiplayer-expansion", "spoils-of-", "flames-of-", "feastday-",
            "cerberus-", "-shortcut", "-pass", "-items", "-suit", "-weapons",
            "-appearance-", "-mount", "-drop-", "holiday-celebration", "robbery",
            "dragon-s-teeth", "legacy-operations", "bespin", "death-star", "outer-rim",
            "rogue-one-scarif", "jaws-of-hakkon", "the-black-emporium", "the-descent",
            "trespasser", "underground-r-201", "expedition", "frontier-s-edge",
            "imc-rising"
        };

        foreach (var kw in dlcKeywords)
        {
            if (slug.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        var specificDlcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "arrival", "genesis", "kasumi-stolen-memory", "lair-of-the-shadow-broker",
            "m-29-incisor-sniper-rifle", "normandy-crash-site", "recon-hood",
            "sentry-interface", "umbra-visor", "zaeed-the-price-of-revenge",
            "the-stone-prisoner", "warden-s-keep", "golems-of-amgarrak", "the-golems-of-amgarrak"
        };

        return specificDlcs.Contains(slug);
    }

    private static string FormatSlugOrIdToTitle(string slug)
    {
        // Custom name overrides for known slugs
        var slugOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "dead-space-classic", "Dead Space" },
            { "simcity-2000", "SimCity 2000" },
            { "command-and-conquer-red-alert-2", "Command & Conquer: Red Alert 2" },
            { "star-wars-battlefront-2", "Star Wars Battlefront II" },
            { "star-wars-jedi-fallen-order", "Star Wars Jedi: Fallen Order" },
            { "star-wars-jedi-survivor", "Star Wars Jedi: Survivor" },
            { "star-wars-squadrons", "Star Wars: Squadrons" },
            { "dragon-age-origins-awakening", "Dragon Age: Origins - Awakening" },
            { "dragon-age-origins", "Dragon Age: Origins" },
            { "dragon-age-inquisition", "Dragon Age: Inquisition" },
            { "plants-vs-zombies", "Plants vs. Zombies" },
            { "zumas-revenge", "Zuma's Revenge" },
            { "syndicate-1993", "Syndicate (1993)" },
            { "ultima-8-pagan", "Ultima VIII: Pagan" },
            { "wing-commander-3-heart-of-the-tiger", "Wing Commander III: Heart of the Tiger" },
            { "steamworld-dig", "SteamWorld Dig" },
            { "syberia-2", "Syberia II" },
            { "need-for-speed-heat", "Need for Speed: Heat" },
            { "medal-of-honor-pacific-assault", "Medal of Honor: Pacific Assault" },
            { "crusader-no-remorse", "Crusader: No Remorse" },
            { "mass-effect-2", "Mass Effect 2" },
            { "mass-effect-legendary-edition", "Mass Effect Legendary Edition" },
            { "the-sims-4", "The Sims 4" },
            { "apex-legends", "Apex Legends" },
            { "battlefield-3", "Battlefield 3" },
            { "bejeweled-3", "Bejeweled 3" },
            { "dungeon-keeper", "Dungeon Keeper" },
            { "peggle", "Peggle" },
            { "theme-hospital", "Theme Hospital" },
            { "titanfall-2", "Titanfall 2" },
            { "skate", "skate." }
        };

        if (slugOverrides.TryGetValue(slug, out var customTitle))
            return customTitle;

        var parts = slug.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var titleParts = parts.Select(p =>
        {
            if (p.Equals("2", StringComparison.OrdinalIgnoreCase)) return "2";
            if (p.Equals("3", StringComparison.OrdinalIgnoreCase)) return "3";
            if (p.Equals("4", StringComparison.OrdinalIgnoreCase)) return "4";
            if (p.Equals("ii", StringComparison.OrdinalIgnoreCase)) return "II";
            if (p.Equals("iii", StringComparison.OrdinalIgnoreCase)) return "III";
            if (p.Equals("iv", StringComparison.OrdinalIgnoreCase)) return "IV";
            if (p.Equals("v", StringComparison.OrdinalIgnoreCase)) return "V";
            if (p.Equals("ea", StringComparison.OrdinalIgnoreCase)) return "EA";
            if (p.Equals("pvz", StringComparison.OrdinalIgnoreCase)) return "PvZ";
            if (p.Equals("dlc", StringComparison.OrdinalIgnoreCase)) return "DLC";
            return char.ToUpper(p[0]) + p.Substring(1);
        });

        return string.Join(" ", titleParts);
    }

    private static LocalManifest ParseOriginMfst(string content, string fallbackId)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in content.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2)
                fields[Uri.UnescapeDataString(parts[0])] = Uri.UnescapeDataString(parts[1]);
        }
        var id = fields.GetValueOrDefault("id") ?? fallbackId;
        var title = fields.GetValueOrDefault("title") ?? EaContentIdResolver.KnownLicenseTitle(EaContentIdResolver.ProductId(id));
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("Missing Origin title or ID.");
        var downloading = fields.GetValueOrDefault("downloading") == "1" &&
            fields.GetValueOrDefault("paused") == "0" &&
            fields.GetValueOrDefault("isrepair") != "1" &&
            fields.GetValueOrDefault("isupdate") != "1" &&
            !string.IsNullOrWhiteSpace(fields.GetValueOrDefault("jobid"));
        return new LocalManifest(id, title, fields.GetValueOrDefault("dipinstallpath"), downloading);
    }

    private void AddOrUpdateGame(
        Dictionary<string, DetectedGame> gamesMap,
        string id,
        string title,
        string? installDir,
        string? exePath,
        bool isInstalled)
    {
        if (string.IsNullOrWhiteSpace(title)) return;

        var key = EaContentIdResolver.ProductId(id);
        if (!LauncherActions.IsEaId(key) && !string.IsNullOrWhiteSpace(installDir))
            key = "path:" + Path.TrimEndingDirectorySeparator(installDir);
        if (gamesMap.TryGetValue(key, out var existing) && (existing.IsInstalled || !isInstalled))
            return;

        if (isInstalled && string.IsNullOrWhiteSpace(exePath))
        {
            Warn($"Cannot verify an EA executable for {title}");
            return;
        }

        gamesMap[key] = new DetectedGame
        {
            Title = title,
            SourceId = key,
            Platform = PlatformId,
            IsOwned = true,
            IsInstalled = isInstalled,
            ExePath = exePath,
            StartDir = installDir
        };
    }

    /// <summary>
    /// Finds the most likely main game executable in a directory,
    /// filtering out known non-game executables.
    /// </summary>
    private string? FindMainExecutable(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return null;
            var exes = Directory.GetFiles(directory, "*.exe", SearchOption.TopDirectoryOnly);
            return exes
                .Where(e => !CustomFolderScanner.IsBlacklistedExecutable(Path.GetFileName(e)))
                .OrderByDescending(e => new FileInfo(e).Length)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn($"Cannot inspect {directory}: {ex.Message}");
            return null;
        }
    }
}

