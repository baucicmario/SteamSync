using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SteamSync.Core.Models;

namespace SteamSync.Core.Steam;

/// <summary>Reads the entire binary KeyValues document or rejects it. A partial list is unsafe for sync.</summary>
public static class ShortcutsVdfParser
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly SteamShortcut Schema = new();

    public static List<SteamShortcut> Parse(string filePath)
    {
        try { return Parse(File.ReadAllBytes(filePath)); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    public static List<SteamShortcut> Parse(byte[] data)
    {
        try { return new Reader(data).ReadDocument(); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 in shortcuts.vdf.", ex); }
    }

    private sealed class Reader(byte[] data)
    {
        private int _offset;

        public List<SteamShortcut> ReadDocument()
        {
            if (Next() != 0 || Text() != "shortcuts")
                throw new InvalidDataException("Missing shortcuts.vdf root.");

            var result = new List<SteamShortcut>();
            var indices = new HashSet<int>();
            while (Next() is var type && type != 8)
            {
                var index = Text();
                if (type != 0 || !int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out var order)
                    || !indices.Add(order))
                    throw new InvalidDataException("Expected a unique numeric shortcut index.");

                var entry = new SteamShortcut(index, order);
                ReadEntry(entry);
                result.Add(entry);
            }
            if (Next() != 8 || _offset != data.Length)
                throw new InvalidDataException("Invalid end of shortcuts.vdf.");
            return result;
        }

        private void ReadEntry(SteamShortcut entry)
        {
            while (Next() is var type && type != 8)
            {
                var key = Text();
                if (Schema.Fields.TryGetValue(key, out var expected) ||
                    string.Equals(key, "sortas", StringComparison.OrdinalIgnoreCase))
                {
                    expected ??= "";
                    if ((expected is uint && type != 2) || (expected is string && type != 1)
                        || (expected is List<string> && type != 0))
                        throw new InvalidDataException($"Invalid field type for {key}.");

                    object value = type switch
                    {
                        1 => Text(),
                        2 => BinaryPrimitives.ReadUInt32LittleEndian(Take(4)),
                        _ => ReadTags(entry)
                    };
                    entry.Fields.AddChecked(key, value);
                }
                else
                {
                    // Unknown scalar or nested object. Validate its framing and retain its exact payload.
                    int start = _offset - 1 - Utf8.GetByteCount(key) - 1;
                    SkipValue(type, 0);
                    entry.Fields.AddChecked(key, data[start.._offset]);
                }
            }
        }

        private List<string> ReadTags(SteamShortcut entry)
        {
            var start = _offset;
            while (Next() is var type && type != 8)
            {
                if (type != 1) throw new InvalidDataException("Expected string tag.");
                Text(); // Preserve exact existing indices, even if they are sparse.
                entry.Tags.Add(Text());
            }
            entry.OriginalTags = (entry.Tags.ToArray(), data[start.._offset]);
            return entry.Tags;
        }

        private void SkipValue(byte type, int depth)
        {
            if (depth > 64) throw new InvalidDataException("Excessive nesting in shortcuts.vdf.");
            switch (type)
            {
                case 0:
                    while (Next() is var child && child != 8)
                    {
                        Text();
                        SkipValue(child, depth + 1);
                    }
                    break;
                case 1: Text(); break;
                case 2 or 3 or 4 or 6: Take(4); break;
                case 7: Take(8); break;
                default: throw new InvalidDataException($"Unsupported binary KeyValues type {type}.");
            }
        }

        private byte Next() => Take(1)[0];

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length > data.Length - _offset) throw new InvalidDataException("Truncated shortcuts.vdf.");
            var bytes = data.AsSpan(_offset, length);
            _offset += length;
            return bytes;
        }

        private string Text()
        {
            int length = data.AsSpan(_offset).IndexOf((byte)0);
            if (length < 0) throw new InvalidDataException("Unterminated string in shortcuts.vdf.");
            return Utf8.GetString(Take(length + 1)[..length]);
        }
    }

    private static void AddChecked(this Dictionary<string, object> fields, string key, object value)
    {
        if (!fields.TryAdd(key, value)) throw new InvalidDataException($"Duplicate shortcut field {key}.");
    }
}
