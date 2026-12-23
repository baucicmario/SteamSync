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
}
