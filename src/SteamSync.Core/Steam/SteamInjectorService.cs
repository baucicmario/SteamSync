using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using System.ComponentModel;

namespace SteamSync.Core.Steam;

/// <summary>Syncs only the requested profiles. Unchecked or deleted managed shortcuts from enabled sources are removed.</summary>
public sealed class SteamInjectorService(SyncLogger? logger = null, string? steamRoot = null, ISteamProcess? process = null,
    SteamOwnership? ownership = null)
{
    public const string SteamSyncTag = "SteamSync";
    public const string InstalledTag = "Installed";
    public const string UninstalledTag = "Uninstalled";
    public const string UninstalledSortPrefix = "zzzzzzzzz ";
    private readonly SyncLogger _logger = logger ?? new SyncLogger(false);

    public Task<SyncResult> SyncAsync(IReadOnlyList<DetectedGame> games, IReadOnlyList<string> profileIds,
        bool includeUninstalled, CancellationToken cancellationToken = default,
        Func<string, string?, bool>? isSourceEnabled = null, bool sortUninstalledLast = false) =>
        RunAsync(games, profileIds, includeUninstalled, false, cancellationToken, null, isSourceEnabled, sortUninstalledLast);

    public Task<SyncResult> ForceSyncAsync(IReadOnlyList<DetectedGame> games, IReadOnlyList<string> profileIds,
        bool includeUninstalled, CancellationToken cancellationToken = default,
        Func<SyncResult, CancellationToken, Task>? beforeRestart = null,
        Func<string, string?, bool>? isSourceEnabled = null, bool sortUninstalledLast = false) =>
        RunAsync(games, profileIds, includeUninstalled, true, cancellationToken, beforeRestart, isSourceEnabled, sortUninstalledLast);

    private Task<SyncResult> RunAsync(IReadOnlyList<DetectedGame> games, IReadOnlyList<string> profileIds,
        bool includeUninstalled, bool force, CancellationToken token,
        Func<SyncResult, CancellationToken, Task>? beforeRestart,
        Func<string, string?, bool>? isSourceEnabled, bool sortUninstalledLast) => Task.Run(async () =>
    {
        var result = new SyncResult();
        var root = steamRoot ?? SteamPathResolver.GetSteamInstallPath();
        if (root == null || profileIds.Count == 0)
        {
            result.Errors.Add("Select at least one available Steam profile in Settings.");
            return result;
        }

        var paths = new Dictionary<string, string>();
        foreach (var id in profileIds.Distinct())
        {
            var path = SteamPathResolver.GetShortcutsVdfPath(id, root);
            if (path == null) result.Errors.Add($"Unavailable Steam profile: {id}.");
            else paths.Add(id, path);
        }
        if (paths.Count == 0) return result;

        // Resolve ownership before Force Sync stops Steam. Never hold a profile mutex across an await.
        var libraries = new Dictionary<string, SteamOwnership.Library>();
        if (ownership?.Enabled == true && games.Any(g => g.IsSelected && g.OfficialSteamAppId is > 0))
        {
            foreach (var id in paths.Keys)
            {
                var snapshot = await ownership.ReadAsync(id, token);
                if (snapshot.Stale) result.Messages.Add($"Steam profile {id}: using cached ownership during a temporary Steam Web API failure.");
                if (snapshot.Owned != null) libraries.Add(id, snapshot.Owned);
                else result.Messages.Add($"Steam profile {id}: ownership unavailable. Check your Steam Web API key, privacy and connection. Continuing without filtering.");
            }
        }

        var steam = process ?? new SteamProcessManager(root);
        token.ThrowIfCancellationRequested();
        bool restart = false;
        try
        {
            try
            {
                restart = force && steam.IsRunning();
                if (restart && !await steam.StopAsync(_logger))
                {
                    result.Errors.Add("Could not stop Steam. Close it manually before syncing.");
                    return result;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                result.Errors.Add(ProcessError(ex));
                _logger.LogError("ForceSync", result.Errors[^1]);
                return result;
            }

            foreach (var (id, path) in paths)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var profile = new ShortcutProfile(path);
                    var updates = profile.Sync(games, includeUninstalled, steam, token, isSourceEnabled,
                        libraries.GetValueOrDefault(id), sortUninstalledLast);
                    result.NativeAppIds.Add(id, updates.Native);
                    if (updates.Native.Count > 0)
                        result.Messages.Add($"Steam profile {id}: skipped {updates.Native.Count} games already owned on Steam.");
                    result.ChangedAppIds.UnionWith(updates.ChangedAppIds);
                    result.ProfileAppIds.Add(id, updates.Ids);
                    result.SyncedAppIds.Add(id, updates.Ids.Keys.ToHashSet());
                    if (updates.Written) result.FilesWritten++;
                    result.ShortcutsAdded += updates.Added;
                    result.ShortcutsUpdated += updates.Updated;
                    result.ShortcutsRemoved += updates.Removed;
                    result.Errors.AddRange(updates.Errors.Select(e => $"Steam profile {id}: {e}"));
                    if (updates.Errors.Count == 0) result.SuccessfulProfiles.Add(id);
                    result.Messages.AddRange(updates.Warnings.Select(w => $"Steam profile {id}: {w}"));
                    _logger.Log("Sync", $"Profile {id}: {updates.Added} added, {updates.Updated} updated, {updates.Removed} removed.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var message = ex is Win32Exception ? ProcessError(ex) : ex.Message;
                    result.Errors.Add($"Steam profile {id}: {message}");
                    _logger.LogError("Sync", $"Profile {id} skipped", ex);
                }
            }

            if (beforeRestart != null) await beforeRestart(result, token);
            return result;
        }
        finally
        {
            if (restart)
            {
                try
                {
                    if (!steam.IsRunning() && !steam.Launch(_logger))
                    {
                        const string message = "Steam could not be restarted. Please start it manually.";
                        result.Errors.Add(message);
                        _logger.LogError("ForceSync", message);
                    }
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Steam could not be restarted: {ex.Message}");
                    _logger.LogError("ForceSync", "Steam restart failed", ex);
                }
            }
        }
    }, token);

    private static string ProcessError(Exception ex) =>
        ex is Win32Exception { NativeErrorCode: 5 } or UnauthorizedAccessException
            ? "Steam access denied. Close Steam manually, including elevated sessions, then retry."
            : $"Could not verify or stop Steam. Close it manually and retry. {ex.Message}";
}

public sealed class SyncResult
{
    public string? LiveShortcutMessage { get; internal set; }
    public bool ShortcutsDeferred { get; internal set; }
    public int ShortcutsAdded { get; internal set; }
    public int ShortcutsUpdated { get; internal set; }
    public int ShortcutsRemoved { get; internal set; }
    public HashSet<uint> ChangedAppIds { get; } = [];
    public int FilesWritten { get; internal set; }
    public List<string> SuccessfulProfiles { get; } = [];
    public Dictionary<string, HashSet<uint>> SyncedAppIds { get; } = [];
    /// <summary>Requested shortcut IDs suppressed for each profile due to native Steam ownership.</summary>
    public Dictionary<string, HashSet<uint>> NativeAppIds { get; } = [];
    /// <summary>Requested library ID to actual Steam shortcut ID for each committed profile.</summary>
    public Dictionary<string, Dictionary<uint, uint>> ProfileAppIds { get; } = [];
    public List<string> Messages { get; } = [];
    public List<string> Errors { get; } = [];
    public bool HasErrors => Errors.Count > 0;
}
