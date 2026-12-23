using System.Text.Json;
using SteamSync.Core.Models;

namespace SteamSync.Core.Data;

/// <summary>One settings snapshot per session. Views save only the properties they edit.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private readonly string _path;
    public AppSettings Current { get; private set; } = new();
    public string? LoadError { get; private set; }

    public SettingsStore(string path)
    {
        _path = Path.GetFullPath(path);
        try
        {
            if (!File.Exists(_path)) return;
            var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(_path), Options);
            if (saved?.CustomScanDirectories == null || saved.SteamGridDbApiKey == null ||
                saved.CustomScanDirectories.Any(string.IsNullOrWhiteSpace) ||
                saved.SelectedProfiles?.Any(id => string.IsNullOrEmpty(id) || !id.All(char.IsAsciiDigit)) == true)
                throw new JsonException("Invalid SteamSync settings.");
            Current = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = $"Check settings.json before syncing. {ex.Message}";
        }
    }

    public void Save(Action<AppSettings> change)
    {
        var next = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.SerializeToUtf8Bytes(Current, Options), Options)!;
        change(next);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, Options);
                stream.Flush(true);
            }
            if (File.Exists(_path))
                File.Replace(temporary, _path, LoadError == null ? _path + ".bak" : _path + $".{Guid.NewGuid():N}.invalid");
            else File.Move(temporary, _path);
            Current = next;
            LoadError = null;
        }
        finally { File.Delete(temporary); }
    }
}
