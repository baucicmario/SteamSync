using System.Text.RegularExpressions;
using SteamSync.Core.Models;

namespace SteamSync.Core.Utilities;

/// <summary>Local evidence only. A missing marker says nothing about VR support.</summary>
public static partial class VrDetectionUtility
{
    [GeneratedRegex(@"(?:^|[\s_()\-])(VR|Virtual Reality|VRChat)(?:$|[\s_()\-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VrMarker();

    [GeneratedRegex(@"(?:^|\s)--?(?:vr(?:mode)?|openvr|openxr|oculus)(?:$|\s|=)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VrFlag();

    // Keep a checked Store result independent of markers that can disappear on a rescan.
    public static bool Refresh(DetectedGame game, bool detectorEvidence = false)
    {
        bool local = detectorEvidence || HasLocalEvidence(game);
        if (!game.StoreChecked || game.OfficialSteamAppId is null or 0)
            game.AutoVR = local ? true : null;
        game.IsVR = game.ManualVR ?? (local || game.AutoVR == true);
        return local;
    }

    public static bool HasLocalEvidence(DetectedGame game) =>
        VrFlag().IsMatch(game.LaunchArguments ?? "") ||
        VrMarker().IsMatch(string.IsNullOrWhiteSpace(game.SourceTitle) ? game.Title : game.SourceTitle) ||
        VrMarker().IsMatch(Path.GetFileNameWithoutExtension(game.ExePath) ?? "");
}
