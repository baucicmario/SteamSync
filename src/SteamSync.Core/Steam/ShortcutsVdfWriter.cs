using System.Globalization;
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

    internal static void Replace(string path, byte[]? before, byte[] after)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            WriteDurable(temp, after);
            var staged = File.ReadAllBytes(temp);
            if (!staged.AsSpan().SequenceEqual(after))
                throw new IOException("Staged shortcuts.vdf differs from the intended output.");
            ShortcutsVdfParser.Parse(staged);
            if (before == null)
            {
                File.Move(temp, path); // Never overwrite a file created since the read.
                return;
            }

            // Keep other writers out between checking the original and the atomic replacement.
            using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (original.Length != before.Length)
                throw new IOException("shortcuts.vdf changed during sync. Retry after Steam exits.");
            var current = new byte[before.Length];
            original.ReadExactly(current);
            if (!current.AsSpan().SequenceEqual(before))
                throw new IOException("shortcuts.vdf changed during sync. Retry after Steam exits.");

            File.Replace(temp, path, path + ".bak");
        }
        finally
        {
            File.Delete(temp);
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
