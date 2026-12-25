namespace SteamSync.Core.Models;

/// <summary>
/// A typed view over an ordered set of binary KeyValues fields. Parsed entries keep
/// their original field names, order, omitted defaults and unknown extensions.
/// </summary>
public sealed class SteamShortcut
{
    internal Dictionary<string, object> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal string? OriginalIndex { get; set; }
    internal (string[] Values, byte[] Bytes)? OriginalTags { get; set; }

    public SteamShortcut()
    {
        AppId = 0;
        AppName = "";
        Exe = "";
        StartDir = "";
        Icon = "";
        ShortcutPath = "";
        LaunchOptions = "";
        IsHidden = false;
        AllowDesktopConfig = true;
        AllowOverlay = true;
        OpenVr = 0;
        DevKit = 0;
        DevKitGameId = "";
        DevKitOverrideAppId = 0;
        LastPlayTime = 0;
        Fields["tags"] = Tags;
    }

    internal SteamShortcut(string index, int order)
    {
        OriginalIndex = index;
        Order = order;
    }

    private uint Number(string name, uint fallback = 0) =>
        Fields.TryGetValue(name, out var value) ? (uint)value : fallback;
    private string Text(string name) => Fields.TryGetValue(name, out var value) ? (string)value : "";

    public int Order { get; set; }
    public uint AppId { get => Number("appid"); set => Fields["appid"] = value; }
    public string AppName { get => Text("AppName"); set => Fields["AppName"] = value; }
    public string Exe { get => Text("Exe"); set => Fields["Exe"] = value; }
    public string StartDir { get => Text("StartDir"); set => Fields["StartDir"] = value; }
    public string Icon { get => Text("icon"); set => Fields["icon"] = value; }
    public string ShortcutPath { get => Text("ShortcutPath"); set => Fields["ShortcutPath"] = value; }
    public string LaunchOptions { get => Text("LaunchOptions"); set => Fields["LaunchOptions"] = value; }
    public bool IsHidden { get => Number("IsHidden") != 0; set => Fields["IsHidden"] = value ? 1u : 0u; }
    public bool AllowDesktopConfig { get => Number("AllowDesktopConfig", 1) != 0; set => Fields["AllowDesktopConfig"] = value ? 1u : 0u; }
    public bool AllowOverlay { get => Number("AllowOverlay", 1) != 0; set => Fields["AllowOverlay"] = value ? 1u : 0u; }
    public uint OpenVr { get => Number("OpenVR"); set => Fields["OpenVR"] = value; }
    public uint DevKit { get => Number("Devkit"); set => Fields["Devkit"] = value; }
    public string DevKitGameId { get => Text("DevkitGameID"); set => Fields["DevkitGameID"] = value; }
    public uint DevKitOverrideAppId { get => Number("DevkitOverrideAppID"); set => Fields["DevkitOverrideAppID"] = value; }
    public uint LastPlayTime { get => Number("LastPlayTime"); set => Fields["LastPlayTime"] = value; }
    public string SortAs { get => Text("sortas"); set => Fields["sortas"] = value; }
    public List<string> Tags { get; set; } = [];
    public bool IsManagedBySteamSync => Tags.Contains("SteamSync");
}
