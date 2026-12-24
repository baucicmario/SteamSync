namespace SteamSync.Core.Detection;

/// <summary>
/// Watches a single directory (non-recursively) for inventory file changes.
/// Callers are responsible for debouncing change notifications.
/// </summary>
public sealed class InventoryWatch : IDisposable
{
    private readonly Action _changed;
    private readonly Action<Exception> _error;
    private readonly Func<string, bool>? _accept;
    private FileSystemWatcher? _watcher;
    private int _disposed;

    public InventoryWatch(string directory, string filter, Action changed, Action<Exception> error,
        bool namesOnly = false, bool includeSubdirectories = false, Func<string, bool>? accept = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(error);

        _changed = changed;
        _error = error;
        _accept = accept;

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directory, filter)
            {
                IncludeSubdirectories = includeSubdirectories,
                NotifyFilter = namesOnly
                    ? NotifyFilters.FileName | NotifyFilters.DirectoryName
                    : NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };

            watcher.Changed += OnChanged;
            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnError;
            watcher.EnableRaisingEvents = true;

            _watcher = watcher;
        }
        catch
        {
            Volatile.Write(ref _disposed, 1);
            if (watcher is not null)
                DetachAndDispose(watcher);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var watcher = Interlocked.Exchange(ref _watcher, null);
        if (watcher is not null)
            DetachAndDispose(watcher);
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (_accept != null && !_accept(e.FullPath))
            return;

        _changed();
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (_accept != null && !_accept(e.FullPath) && !_accept(e.OldFullPath))
            return;

        _changed();
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _error(e.GetException());
    }

    private void DetachAndDispose(FileSystemWatcher watcher)
    {
        watcher.Changed -= OnChanged;
        watcher.Created -= OnChanged;
        watcher.Deleted -= OnChanged;
        watcher.Renamed -= OnRenamed;
        watcher.Error -= OnError;

        try
        {
            watcher.EnableRaisingEvents = false;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException)
        {
            // Watcher may have failed to start or its directory may no longer exist.
        }
        finally
        {
            watcher.Dispose();
        }
    }
}
