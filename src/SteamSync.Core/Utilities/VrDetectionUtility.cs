using System.Text.RegularExpressions;
using SteamSync.Core.Models;

namespace SteamSync.Core.Utilities;

/// <summary>Local evidence only. A missing marker says nothing about VR support.</summary>
public static partial class VrDetectionUtility
{
    [GeneratedRegex(@"(?:^|[\s_()\-])(VR|Virtual Reality|VRChat)(?:$|[\s_()\-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VrMarker();

    [GeneratedRegex(@"(?:^|\s)--?vr(?:mode)?(?:$|\s|=)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VrFlag();

    public static bool HasLocalEvidence(DetectedGame game) =>
        VrFlag().IsMatch(game.LaunchArguments ?? "") ||
        VrMarker().IsMatch(string.IsNullOrWhiteSpace(game.SourceTitle) ? game.Title : game.SourceTitle) ||
        VrMarker().IsMatch(Path.GetFileNameWithoutExtension(game.ExePath) ?? "") ||
        VrMarker().IsMatch(Path.GetFileName(Path.GetDirectoryName(game.ExePath)) ?? "");
}
