using Windows.Management.Deployment;
using System.Xml.Linq;
using SteamSync.Core.Models;

namespace SteamSync.Core.Detection;

/// <summary>
/// Detects installed Xbox / Windows Store games from the current user's Windows package inventory.
/// 
/// Note: Due to Xbox app limitations, offline detection of uninstalled owned games is not possible. 
/// The Xbox app does not maintain a local, human-readable database of a user's library.
/// Entitlements for uninstalled games are queried dynamically from Microsoft's servers via internal authenticated APIs, 
/// which cannot be accessed offline or easily replicated without an online OAuth flow.
/// Therefore, this detector is strictly limited to locally installed Appx/MSIXVC packages.
/// </summary>
public class XboxDetector : DetectorStatus, IGameDetector
{
    public string Name => "Xbox (Installed)";
    public string PlatformId => "Xbox";

    internal sealed record PackageInfo(string Name, string Family, string Location);
    private readonly Func<CancellationToken, IEnumerable<PackageInfo>> _inventory;

    public XboxDetector() => _inventory = ReadPackages;
    internal XboxDetector(Func<CancellationToken, IEnumerable<PackageInfo>> inventory) => _inventory = inventory;

    public Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default)
    {
        StartScan(cancellationToken);
        var games = new List<DetectedGame>();
        try
        {
            foreach (var package in _inventory(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProcessPackage(package, games);
            }
            InventoryRead = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn($"Error retrieving Xbox games: {ex.Message}");
        }
        return Task.FromResult<IReadOnlyList<DetectedGame>>(games);
    }

    private IEnumerable<PackageInfo> ReadPackages(CancellationToken token)
    {
        var manager = new PackageManager();
        foreach (var package in manager.FindPackagesForUserWithPackageTypes(string.Empty, PackageTypes.Main))
        {
            token.ThrowIfCancellationRequested();
            PackageInfo info;
            try
            {
                info = new(package.Id.Name, package.Id.FamilyName, package.InstalledLocation.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn($"Cannot access package location: {ex.Message}");
                continue;
            }
            yield return info;
        }
    }

    private void ProcessPackage(PackageInfo package, List<DetectedGame> games)
    {
        var (name, packageFamilyName, installLocation) = package;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(installLocation) ||
            !LauncherActions.ValidId(packageFamilyName))
        {
            Warn($"Package metadata unavailable for {name}");
            return;
        }

        try
        {
            var file = new FileInfo(Path.Combine(installLocation, "AppxManifest.xml"));
            var app = Cache == null ? ReadGame(file) : Cache.Read(file, () => ReadGame(file));
            if (app == null) return;
            var game = new DetectedGame
            {
                Title = string.IsNullOrWhiteSpace(app.DisplayName) || app.DisplayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)
                    ? name : app.DisplayName,
                Platform = PlatformId,
                SourceId = $"{packageFamilyName}!{app.Id}",
                IsOwned = true,
                IsInstalled = true,
                StartDir = installLocation,
                ExePath = LauncherActions.Explorer,
                LaunchArguments = $@"shell:AppsFolder\{packageFamilyName}!{app.Id}"
            };
            LauncherActions.SetProtocol(game, $"ms-windows-store://pdp/?PFN={packageFamilyName}");
            games.Add(game);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn($"Error reading package {name}: {ex.Message}");
        }
    }

    private sealed record PackageGame(string Id, string? DisplayName);

    private static PackageGame? ReadGame(FileInfo file)
    {
        var root = XDocument.Load(file.FullName).Root ?? throw new InvalidDataException("Missing package.");
        var ns = root.Name.Namespace;
        var properties = root.Element(ns + "Properties") ?? throw new InvalidDataException("Missing package properties.");
        var category = properties.Element(ns + "Category")?.Value;
        var apps = root.Element(ns + "Applications")?.Elements(ns + "Application").ToArray() ?? [];
        var matches = apps.Where(app =>
            app.Attribute("Executable")?.Value.Contains("GameLaunchHelper", StringComparison.OrdinalIgnoreCase) == true ||
            app.Descendants().Any(e => e.Name.LocalName == "Protocol" &&
                e.Attribute("Name")?.Value.StartsWith("ms-xbl-", StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        if (matches.Length == 0 && category?.Contains("game", StringComparison.OrdinalIgnoreCase) == true)
            matches = apps;
        if (matches.Length == 0) return null;
        if (matches.Length > 1) throw new InvalidDataException("Ambiguous game application entries.");
        var id = matches[0].Attribute("Id")?.Value;
        if (!LauncherActions.ValidId(id)) throw new InvalidDataException("Missing or invalid application ID.");
        return new PackageGame(id!, properties.Element(ns + "DisplayName")?.Value);
    }

    /// <summary>
    /// Resolves the explorer.exe path or Xbox app / Store launcher path.
    /// </summary>
    public static string GetXboxLauncherPath()
    {
        var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (File.Exists(explorerPath)) return explorerPath;

        var cmdPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        if (File.Exists(cmdPath)) return cmdPath;

        return "explorer.exe";
    }
}
