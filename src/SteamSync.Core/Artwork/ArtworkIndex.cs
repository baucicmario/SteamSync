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
        DirectoryPath = Path.GetFullPath(directory);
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

    public bool Contains(string stem) => _paths.ContainsKey(stem);

    public string? GetTarget(string stem, string variant, ArtworkIndex index)
    {
        if (!_paths.TryGetValue(stem, out var existing)) return Path.Combine(DirectoryPath, stem + ".png");
        if (!index.Written.TryGetValue(existing, out var previous) || previous.Variant == variant) return null;
        return ArtworkIndex.SameContent(existing, previous.Hash) ? existing : null;
    }
}

/// <summary>Store ownership fingerprints separately from Steam, so edited and pre-existing files are protected.</summary>
internal sealed class ArtworkIndex
{
    public sealed record Output(string Variant, string Hash);
    public ConcurrentDictionary<string, Output> Written { get; init; } = new();
    public ConcurrentDictionary<string, DateTime> MissingUntil { get; init; } = new();
    public ConcurrentDictionary<string, string> Originals { get; init; } = new();
    internal bool Changed { get; private set; }

    public void Defer(string key, DateTime until)
    {
        MissingUntil[key] = until;
        Changed = true;
    }

    public void Remember(string path, string variant, string hash)
    {
        Written[path] = new(variant, hash);
        Changed = true;
    }

    public static ArtworkIndex Load(string path)
    {
        if (!File.Exists(path)) return new();
        using var stream = File.OpenRead(path);
        var index = JsonSerializer.Deserialize<ArtworkIndex>(stream);
        return index is { Written: not null, MissingUntil: not null, Originals: not null } &&
            index.Written.Values.All(output => output is { Hash.Length: 64, Variant.Length: > 0 })
            ? index : throw new InvalidDataException("Invalid artwork index.");
    }

    public static bool SameContent(string path, string hash)
    {
        using var current = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(current)) == hash;
    }

    public static void Write(string path, byte[] bytes, string? expectedHash = null, bool cache = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (expectedHash != null && !SameContent(path, expectedHash))
                throw new IOException("Artwork was edited during sync. Preserving the newer version.");
            File.Move(temporary, path, overwrite: cache || expectedHash != null);
        }
        finally { File.Delete(temporary); }
    }
}
