using System.Text.Json;
using SteamSync.Core.Logging;

namespace SteamSync.Core.Detection;

/// <summary>Cache parsed local metadata only. Existence and installation checks still run on every scan.</summary>
internal sealed class DiscoveryCache
{
    private sealed record Entry(long Length, long Timestamp, JsonElement Value);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _file;
    private readonly SyncLogger _logger;
    private bool _dirty;
    private int _hits, _misses;
    public int Hits => _hits;
    public int Misses => _misses;

    public DiscoveryCache(string directory, bool refresh, SyncLogger logger)
    {
        _file = Path.Combine(directory, "discovery-v1.json");
        _logger = logger;
        _dirty = refresh;
        if (refresh || !File.Exists(_file)) return;
        try
        {
            using var stream = File.OpenRead(_file);
            var saved = JsonSerializer.Deserialize<Dictionary<string, Entry>>(stream);
            if (saved != null)
                foreach (var (key, entry) in saved)
                    if (entry != null && entry.Value.ValueKind != JsonValueKind.Undefined) _entries[key] = entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogError("Detection", "Ignoring unreadable discovery cache", ex);
        }
    }

    public T Read<T>(FileInfo file, Func<T> parse)
    {
        var length = file.Length;
        var stamp = file.LastWriteTimeUtc.Ticks;
        if (_entries.TryGetValue(file.FullName, out var saved) && saved.Length == length && saved.Timestamp == stamp)
        {
            try
            {
                var value = saved.Value.Deserialize<T>();
                Interlocked.Increment(ref _hits);
                return value!;
            }
            catch (JsonException) { _entries.TryRemove(file.FullName, out _); }
        }
        Interlocked.Increment(ref _misses);
        var result = parse();
        file.Refresh();
        if (!file.Exists || file.Length != length || file.LastWriteTimeUtc.Ticks != stamp)
            throw new IOException($"File changed during scan: {file.FullName}");
        _entries[file.FullName] = new(length, stamp, JsonSerializer.SerializeToElement(result));
        _dirty = true;
        return result;
    }

    public void Save()
    {
        if (!_dirty) return;
        var tmp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            using (var stream = File.Create(tmp)) JsonSerializer.Serialize(stream, _entries);
            File.Move(tmp, _file, true);
            _dirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Detection", "Could not save discovery cache", ex);
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError("Detection", "Could not remove temporary cache", ex);
            }
        }
    }
}
