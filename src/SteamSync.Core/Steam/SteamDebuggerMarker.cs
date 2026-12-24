using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SteamSync.Core.Steam;

/// <summary>Track the exact file we created, never infer ownership from a marker's name.</summary>
public static class SteamDebuggerMarker
{
    private const string Name = ".cef-enable-remote-debugging";

    public static string? Enable(string root, string? previous)
    {
        var path = Path.Combine(root, Name);
        if (!File.Exists(Path.Combine(root, "steam.exe")))
            throw new IOException("Steam installation not found.");
        if (File.Exists(path)) return previous;
        using var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        return Identity(file);
    }

    public static bool RemoveOwned(string root, string? expected)
    {
        var path = Path.Combine(root, Name);
        if (!File.Exists(path)) return !Directory.Exists(path);
        if (string.IsNullOrEmpty(expected)) return false;
        // DELETE + FILE_READ_ATTRIBUTES, OPEN_EXISTING, OPEN_REPARSE_POINT.
        // Delete through the validated handle so a replacement at this path cannot be removed.
        using var file = CreateFileW(path, 0x10080, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (file.IsInvalid || Identity(file) != expected) return false;
        int delete = 1;
        return SetFileInformationByHandle(file, 4, ref delete, sizeof(int));
    }

    private static string? Identity(SafeFileHandle file)
    {
        if (!GetFileInformationByHandle(file, out var info) || info.Links != 1 ||
            info.SizeHigh != 0 || info.SizeLow != 0 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return null;
        return $"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}:{info.CreatedHigh:X8}{info.CreatedLow:X8}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public FileAttributes Attributes;
        public uint CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);

    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int data, int size);
}
