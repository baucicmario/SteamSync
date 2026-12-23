using Microsoft.Win32;

namespace SteamSync.Core.Steam;

/// <summary>
/// Locates the Steam installation directory and userdata paths on Windows.
/// Reads the Steam install path from the registry and enumerates user directories.
/// </summary>
public class SteamPathResolver
{
    private const string SteamRegistryPath = @"SOFTWARE\WOW6432Node\Valve\Steam";
    private const string SteamRegistryPath32 = @"SOFTWARE\Valve\Steam";

    /// <summary>
    /// Gets the Steam installation directory from the registry.
    /// </summary>
    public static string? GetSteamInstallPath()
    {
        // Try 64-bit registry view first
        using var key = Registry.LocalMachine.OpenSubKey(SteamRegistryPath);
        var path = key?.GetValue("InstallPath") as string;
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            return path;

        // Try 32-bit registry view
        using var alternateKey = Registry.LocalMachine.OpenSubKey(SteamRegistryPath32);
        path = alternateKey?.GetValue("InstallPath") as string;
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            return path;

        // Try common default locations
        var defaults = new[]
        {
            @"C:\Program Files (x86)\Steam",
            @"C:\Program Files\Steam",
            @"D:\Steam",
            @"D:\SteamLibrary",
        };

        return defaults.FirstOrDefault(Directory.Exists);
    }

    /// <summary>
    /// Gets the Steam executable path.
    /// </summary>
    public static string? GetSteamExePath()
    {
        var installPath = GetSteamInstallPath();
        if (installPath == null) return null;

        var exePath = Path.Combine(installPath, "steam.exe");
        return File.Exists(exePath) ? exePath : null;
    }

    /// <summary>
    /// Gets the userdata directory containing per-user configuration.
    /// </summary>
    public static string? GetUserDataPath(string? steamRoot = null)
    {
        var installPath = steamRoot ?? GetSteamInstallPath();
        if (installPath == null) return null;

        var userDataPath = Path.Combine(installPath, "userdata");
        return Directory.Exists(userDataPath) ? userDataPath : null;
    }

    /// <summary>
    /// Enumerates all Steam user IDs (numeric directory names under userdata/).
    /// </summary>
    public static IReadOnlyList<string> GetUserIds(string? steamRoot = null)
    {
        var userDataPath = GetUserDataPath(steamRoot);
        if (userDataPath == null)
            return Array.Empty<string>();

        return Directory.EnumerateDirectories(userDataPath)
            .Select(Path.GetFileName)
            .Where(IsUserId)
            .Cast<string>()
            .ToList();
    }

    /// <summary>
    /// Gets the shortcuts.vdf file path for a specific user.
    /// </summary>
    public static string? GetShortcutsVdfPath(string userId, string? steamRoot = null)
    {
        var userDataPath = GetUserDataPath(steamRoot);
        if (userDataPath == null || !IsUserId(userId) || !Directory.Exists(Path.Combine(userDataPath, userId))) return null;

        var vdfPath = Path.Combine(userDataPath, userId, "config", "shortcuts.vdf");
        return vdfPath; // May not exist yet (first sync)
    }

    /// <summary>
    /// Gets the grid artwork directory for a specific user.
    /// </summary>
    public static string? GetGridPath(string userId, string? steamRoot = null)
    {
        var path = GetShortcutsVdfPath(userId, steamRoot);
        return path == null ? null : Path.Combine(Path.GetDirectoryName(path)!, "grid");
    }

    private static bool IsUserId(string? value) => !string.IsNullOrEmpty(value) && value.All(char.IsAsciiDigit);
}
