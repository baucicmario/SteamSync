namespace SteamSync.Core.Detection;

/// <summary>
/// A launcher may yield usable games even when its installation inventory is incomplete.
/// Only a positive observation of that inventory permits absence-based reconciliation.
/// </summary>
public abstract class DetectorStatus
{
    protected static EnumerationOptions RecursiveFiles { get; } = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };
    private readonly List<string> _warnings = [];
    protected bool InventoryRead { get; set; }
    private readonly List<string> _notices = [];
    internal IReadOnlyList<string> Notices => _notices;
    protected void Notice(string message) => _notices.Add(message);
    public IReadOnlyList<string> Warnings => _warnings;
    public bool CanReconcile => InventoryRead && _warnings.Count == 0;
    internal DiscoveryCache? Cache { get; set; }

    protected void StartScan(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _warnings.Clear();
        _notices.Clear();
        InventoryRead = false;
    }

    protected void Warn(string message) => _warnings.Add(message);

    // Directory.Exists returns false for access failures and disconnected volumes too.
    protected bool CheckInstall([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        if (Directory.Exists(directory)) return true;
        Warn($"Installation path unavailable: {directory}");
        return false;
    }

    // True only when a fully-qualified path is provably absent on a ready, fixed, non-redirected volume.
    protected static bool IsMissingLocalDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) return false;
        try
        {
            File.GetAttributes(directory);
            return false;
        }
        catch (IOException ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            try
            {
                var volume = new DriveInfo(Path.GetPathRoot(directory)!);
                return volume.DriveType == DriveType.Fixed && volume.IsReady && !IsRedirected(directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    protected static bool IsEmptyLocalDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) return false;
        try
        {
            return File.GetAttributes(directory).HasFlag(FileAttributes.Directory) &&
                   !Directory.EnumerateFileSystemEntries(directory).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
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
}
