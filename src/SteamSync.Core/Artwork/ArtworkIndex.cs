using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace SteamSync.Core.Artwork;

/// <summary>Snapshot filenames once per selected profile. Unknown files always belong to the user.</summary>
internal sealed class GridInventory
{
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    public string DirectoryPath { get; }

    public GridInventory(string directory)
    {
        DirectoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (File.Exists(DirectoryPath)) throw new IOException("The grid path is a file.");
        if (!Directory.Exists(DirectoryPath)) return;
        foreach (var path in Directory.EnumerateFiles(DirectoryPath))
        {
            if (Path.GetExtension(path).ToLowerInvariant() is not
                (".png" or ".jpg" or ".jpeg" or ".ico" or ".webp" or ".gif" or ".tga" or ".bmp" or ".apng")) continue;
            var stem = Path.GetFileNameWithoutExtension(path);
            // Multiple variants can include an alternate manually selected extension. Leave them all alone.
            if (!_paths.TryAdd(stem, path)) _paths[stem] = string.Empty;
        }
    }

    public string? RecordedPath(string stem) => _paths.GetValueOrDefault(stem);

    public bool Contains(string stem) => _paths.ContainsKey(stem);

    public string? GetTarget(string stem, string variant, ArtworkIndex index, string? compatibleVariant = null)
    {
        if (!_paths.TryGetValue(stem, out var existing)) return Path.Combine(DirectoryPath, stem + ".png");
        if (!index.Written.TryGetValue(existing, out var previous) || previous.Variant == variant ||
            previous.Variant == compatibleVariant) return null;
        return ArtworkIndex.SameContent(existing, previous.Hash) ? existing : null;
    }
}

/// <summary>Store ownership fingerprints separately from Steam, so edited and pre-existing files are protected.</summary>
internal sealed class ArtworkIndex
{
    public sealed record Output(string Variant, string Hash,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool LivePending = false);
    public ConcurrentDictionary<string, Output> Written { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, DateTime> MissingUntil { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, string> Originals { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool Changed { get; private set; }

    public void Defer(string key, DateTime until)
    {
        MissingUntil[key] = until;
        Changed = true;
    }

    public void ForgetOriginal(string path)
    {
        if (Originals.TryRemove(path, out _)) Changed = true;
    }

    public void ClearMissing(string key)
    {
        if (MissingUntil.TryRemove(key, out _)) Changed = true;
    }

    public void Remember(string path, string variant, string hash, bool livePending = false)
    {
        var next = new Output(variant, hash, livePending);
        if (Written.GetValueOrDefault(path) == next) return;
        Written[path] = next;
        Changed = true;
    }

    public static ArtworkIndex Load(string path)
    {
        if (!File.Exists(path)) return new();
        using var stream = File.OpenRead(path);
        var index = JsonSerializer.Deserialize<ArtworkIndex>(stream);
        if (index is not { Written: not null, MissingUntil: not null, Originals: not null } ||
            !index.Originals.Values.All(hash => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit)) ||
            !index.Written.Values.All(output => output is { Hash.Length: 64, Variant.Length: > 0 }))
            throw new InvalidDataException("Invalid artwork index.");
        // JSON creates dictionaries with the default comparer. Never pick an arbitrary
        // fingerprint when an older manifest contains conflicting spellings of a path.
        try
        {
            return new ArtworkIndex
            {
                Written = new(index.Written, StringComparer.OrdinalIgnoreCase),
                MissingUntil = new(index.MissingUntil, StringComparer.OrdinalIgnoreCase),
                Originals = new(index.Originals, StringComparer.OrdinalIgnoreCase)
            };
        }
        catch (ArgumentException ex) { throw new InvalidDataException("Ambiguous artwork index paths.", ex); }
    }

    public static bool SameContent(string path, string hash)
    {
        using var current = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(current)) == hash;
    }

    public static void Write(string path, byte[] bytes, string? expectedHash = null, bool cache = false,
        Action<string, string, string>? replace = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                // The PNG cache is disposable. Durable writes matter for grid files and ownership.
                if (!cache || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    stream.Flush(flushToDisk: true);
            }
            if (expectedHash == null)
            {
                File.Move(temporary, path, overwrite: cache);
                return;
            }
            if (!SameContent(path, expectedHash))
                throw new IOException("Artwork was edited during sync. Preserving the newer version.");
            // Verify what was actually replaced. Never discard an edit made in the final gap.
            string displaced = temporary + ".displaced";
            (replace ?? File.Replace)(temporary, path, displaced);
            if (!SameContent(displaced, expectedHash))
                throw new IOException($"Concurrent artwork edit preserved at {displaced}. Review both versions.");
            TryDelete(displaced);
        }
        finally { TryDelete(temporary); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
