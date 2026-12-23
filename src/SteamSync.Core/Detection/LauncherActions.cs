using SteamSync.Core.Models;

namespace SteamSync.Core.Detection;

/// <summary>Build argument lists only from product identifiers. Never use a display title as a command.</summary>
public static class LauncherActions
{
    internal static string Explorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    internal static bool ValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 200 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static void SetProtocol(DetectedGame game, string uri)
    {
        game.InstallExe = Explorer;
        game.InstallArguments = $"\"{uri}\"";
    }

    internal static void Configure(DetectedGame game)
    {
        var id = game.SourceId;
        if (game.Platform == "EA" && IsEaId(id))
        {
            SetProtocol(game, $"origin2://game/launch?offerIds={Uri.EscapeDataString(id)}&autoDownload=1");
        }
        else if (ValidId(id))
        {
            switch (game.Platform)
            {
                case "GOG" when id.All(char.IsAsciiDigit):
                    SetProtocol(game, $"goggalaxy://openGameView/{id}");
                    break;
                case "Ubisoft" when id.All(char.IsAsciiDigit) && id != "0":
                    SetProtocol(game, $"uplay://install/{id}");
                    if (game.IsInstalled)
                    {
                        game.ExePath = Explorer;
                        game.StartDir = Path.GetDirectoryName(Explorer);
                        game.LaunchArguments = $"\"uplay://launch/{id}/0\"";
                    }
                    break;
                case "BattleNet" when BattleNetDetector.IsProductCode(id):
                    SetProtocol(game, $"battlenet://{id}");
                    break;
            }
        }

        if (!game.IsInstalled)
        {
            game.ExePath = game.InstallExe;
            // The product is already downloading. Open the client without issuing another install.
            game.LaunchArguments = game.IsInstalling && game.Platform == "EA"
                ? "\"origin2://\"" : game.InstallArguments;
            game.StartDir = Path.GetDirectoryName(game.InstallExe);
        }
    }

    internal static bool IsEaId(string id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':') &&
        (id.StartsWith("Origin.OFR.", StringComparison.OrdinalIgnoreCase) ||
         id.StartsWith("OFB-", StringComparison.OrdinalIgnoreCase) && id.Contains(':') ||
         id.StartsWith("DR:", StringComparison.OrdinalIgnoreCase) ||
         id.Split('_')[0] is { Length: > 0 } number && number.All(char.IsAsciiDigit));
}
