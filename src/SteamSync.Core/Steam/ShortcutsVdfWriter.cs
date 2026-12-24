using System.Globalization;
using System.Security.Cryptography;
using SteamSync.Core.Models;

namespace SteamSync.Core.Steam;

/// <summary>Lossless binary KeyValues serialization and recoverable file replacement.</summary>
public static class ShortcutsVdfWriter
{
    public static void Write(string filePath, IReadOnlyList<SteamShortcut> shortcuts)
    {
        var before = ReadExisting(filePath);
        if (before != null) ShortcutsVdfParser.Parse(before);
        var after = Serialize(shortcuts);
        if (!after.AsSpan().SequenceEqual(before))
            Replace(filePath, before, after);
    }

    internal static byte[]? ReadExisting(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal sealed class BeforeCommitException(Exception cause)
        : IOException($"Shortcut commit did not start. {cause.Message}", cause);

    internal static void TryDelete(string temporary)
    {
        try { File.Delete(temporary); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Replacement is atomic but not conditional. Verify the file actually displaced,
    // including after a crash, before rotating it into the ordinary backup slot.
    internal static void FinishBackup(string path, string? expectedHash, bool required = false)
    {
        var displaced = path + ".steamsync.displaced";
        var bytes = required ? File.ReadAllBytes(displaced) : ReadExisting(displaced);
        if (bytes == null) return;
        if (expectedHash != Convert.ToHexString(SHA256.HashData(bytes)))
            throw new IOException("Concurrent shortcut edit preserved in shortcuts.vdf.steamsync.displaced. Review both files before syncing.");
        File.Move(displaced, path + ".bak", overwrite: true);
    }

    internal static void Replace(string path, byte[]? before, byte[] after,
        Action<string, string, string>? replace = null, ISteamProcess? steam = null)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool committing = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            WriteDurable(temp, after);
            var staged = File.ReadAllBytes(temp);
            if (!staged.AsSpan().SequenceEqual(after))
                throw new IOException("Staged shortcuts.vdf differs from the intended output.");
            ShortcutsVdfParser.Parse(staged);
            FinishBackup(path, null); // Never overwrite an unresolved conflict.
            if (steam?.IsRunning() == true)
                throw new IOException("Steam started while staging shortcuts. Retry after Steam exits.");
            if (before == null)
            {
                if (File.Exists(path)) throw new IOException("Steam created shortcuts.vdf during sync.");
                committing = true;
                File.Move(temp, path); // Never overwrite a file created since the read.
                return;
            }

            // ReadAllBytes denies write and delete sharing on Windows until the read finishes.
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(before))
                throw new IOException("shortcuts.vdf changed during sync. Retry after Steam exits.");

            committing = true;
            (replace ?? File.Replace)(temp, path, path + ".steamsync.displaced");
            FinishBackup(path, Convert.ToHexString(SHA256.HashData(before)), required: true);
        }
        catch (Exception ex) when (!committing && ex is IOException or UnauthorizedAccessException or InvalidDataException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new BeforeCommitException(ex);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    internal static void WriteDurable(string path, byte[] data)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(data);
        output.Flush(flushToDisk: true);
    }

    public static byte[] Serialize(IReadOnlyList<SteamShortcut> shortcuts)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, ShortcutsVdfParser.Utf8);
        Header(writer, 0, "shortcuts");

        // Leave sparse/original Steam indices alone. New entries use the next unused index.
        var reserved = shortcuts.Where(s => s.OriginalIndex != null).Select(s => s.Order).ToHashSet();
        int next = 0;
        foreach (var shortcut in shortcuts)
        {
            while (reserved.Contains(next)) next++;
            Header(writer, 0, shortcut.OriginalIndex ?? (next++).ToString(CultureInfo.InvariantCulture));

            foreach (var (name, value) in shortcut.Fields)
            {
                switch (value)
                {
                    case string text:
                        Header(writer, 1, name);
                        Text(writer, text);
                        break;
                    case uint number:
                        Header(writer, 2, name);
                        writer.Write(number);
                        break;
                    case List<string>:
                        WriteTags(writer, name, shortcut);
                        break;
                    case byte[] raw:
                        writer.Write(raw);
                        break;
                    default: throw new InvalidDataException($"Invalid field value for {name}.");
                }
            }
            if (!shortcut.Fields.ContainsKey("tags") && shortcut.Tags.Count > 0)
                WriteTags(writer, "tags", shortcut);
            writer.Write((byte)8);
        }
        writer.Write((byte)8);
        writer.Write((byte)8);
        return stream.ToArray();
    }

    private static void WriteTags(BinaryWriter writer, string name, SteamShortcut shortcut)
    {
        Header(writer, 0, name);
        if (shortcut.OriginalTags is { } original && shortcut.Tags.SequenceEqual(original.Values))
        {
            writer.Write(original.Bytes);
            return;
        }

        for (int i = 0; i < shortcut.Tags.Count; i++)
        {
            Header(writer, 1, i.ToString(CultureInfo.InvariantCulture));
            Text(writer, shortcut.Tags[i]);
        }
        writer.Write((byte)8);
    }

    private static void Header(BinaryWriter writer, byte type, string key)
    {
        writer.Write(type);
        Text(writer, key);
    }

    private static void Text(BinaryWriter writer, string value)
    {
        if (value.Contains('\0')) throw new InvalidDataException("A shortcut field contains an embedded null.");
        writer.Write(ShortcutsVdfParser.Utf8.GetBytes(value));
        writer.Write((byte)0);
    }
}
