using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using SteamSync.Core.Models;

namespace SteamSync.Core.Data;

/// <summary>One settings snapshot per session. Views save only the properties they edit.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private readonly string _path;
    private string? _revision;
    public AppSettings Current { get; private set; } = new();
    public string? LoadError { get; private set; }

    public SettingsStore(string path)
    {
        _path = Path.GetFullPath(path);
        try
        {
            var bytes = ReadFile();
            if (bytes == null) return;
            _revision = Revision(bytes);
            Current = Validate(JsonSerializer.Deserialize<AppSettings>(bytes, Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = $"Check settings.json before syncing. {ex.Message}";
        }
    }

    private byte[]? ReadFile()
    {
        try { return File.ReadAllBytes(_path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string Revision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static AppSettings Validate(AppSettings? settings)
    {
        if (settings?.CustomScanDirectories == null || settings.SteamGridDbApiKey == null ||
            settings.SelectedProfiles?.Any(id => string.IsNullOrEmpty(id) || !id.All(char.IsAsciiDigit)) == true)
            throw new JsonException("Invalid SteamSync settings.");
        foreach (var root in settings.CustomScanDirectories)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) ||
                root.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new JsonException("Custom game folders must be valid absolute paths.");
            try { _ = Path.GetFullPath(root); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new JsonException("Invalid custom game folder.", ex);
            }
        }
        settings.LauncherPriority = AppSettings.NormalizeLauncherPriority(settings.LauncherPriority);
        settings.AutoSyncMinutes = Math.Clamp(settings.AutoSyncMinutes, 2, 1440);
        return settings;
    }

    public void Save(Action<AppSettings> change)
    {
        using var mutex = new Mutex(false, "SteamSync-Settings-" + Revision(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        try
        {
            if (!mutex.WaitOne(0)) throw new IOException("Another session is saving settings. Retry shortly.");
        }
        catch (AbandonedMutexException) { /* Acquired. Check the on-disk revision below. */ }
        try { SaveLocked(change); }
        finally { mutex.ReleaseMutex(); }
    }

    private void SaveLocked(Action<AppSettings> change)
    {
        var next = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.SerializeToUtf8Bytes(Current, Options), Options)!;
        change(next);
        if (LoadError != null && (next.IncludeUninstalledGames != Current.IncludeUninstalledGames ||
            next.SortUninstalledLast != Current.SortUninstalledLast ||
            next.ShowMatchReviewPrompt != Current.ShowMatchReviewPrompt ||
            next.PrioritiseLaunchers != Current.PrioritiseLaunchers))
            throw new InvalidOperationException("Repair and save Settings before changing library preferences.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Validate(next), Options);
        var revision = Revision(bytes);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            var current = ReadFile();
            if ((current == null ? null : Revision(current)) != _revision)
                throw new IOException("Settings changed outside this session. Reload before saving.");
            if (current != null)
                File.Replace(temporary, _path, LoadError == null ? _path + ".bak" : _path + $".{Guid.NewGuid():N}.invalid");
            else File.Move(temporary, _path);
            Current = next;
            _revision = revision;
            LoadError = null;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
