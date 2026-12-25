using System.Text;
using System.Text.RegularExpressions;
using SteamSync.Core.Models;

namespace SteamSync.Core.Utilities;

/// <summary>
/// Detects cross-launcher duplicate games by normalized title and selects the
/// highest-priority version according to the configured launcher order.
/// </summary>
public static partial class GamePrioritizer
{
    private static readonly string[] Numerals =
        ["II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI", "XII", "XIII", "XIV", "XV", "XVI", "XVII", "XVIII", "XIX", "XX"];

    [GeneratedRegex(@"\p{Mn}+")]
    private static partial Regex Accents();

    [GeneratedRegex(@"(?<=\d),(?=\d)")]
    private static partial Regex DigitComma();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"^THE\s+(?=\S)")]
    private static partial Regex LeadingThe();

    // Normalize standalone installment numbers 2-20 after a title word (e.g. "4" <-> "IV", "5" <-> "V")
    // without touching years (2077, 1942), edition words, remakes, or single-token numeric titles.
    [GeneratedRegex(@"(?<=\S\s)(?:[2-9]|1[0-9]|20)\b")]
    private static partial Regex InstallmentNumber();

    private static string PlatformOf(DetectedGame game) =>
        string.IsNullOrWhiteSpace(game.SourcePlatform) ? game.Platform : game.SourcePlatform;

    /// <summary>
    /// Computes a canonical duplicate-detection key for a game while preserving
    /// sequel numbers, release years, remakes, and distinct edition markers.
    /// Returns an empty string when the game has no usable title.
    /// </summary>
    public static string GetDuplicateKey(DetectedGame game) =>
        GetDuplicateKey(string.IsNullOrWhiteSpace(game.Title) ? game.SourceTitle : game.Title);

    /// <summary>
    /// Computes a canonical duplicate-detection key for a game title.
    /// </summary>
    public static string GetDuplicateKey(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var sanitized = TitleSanitizer.Sanitize(title);
        if (string.IsNullOrWhiteSpace(sanitized)) return string.Empty;

        var plain = Accents().Replace(sanitized.Normalize(NormalizationForm.FormD), "")
            .Replace("'", "")
            .Replace("\u2019", "")
            .Replace("\u2018", "")
            .Replace("`", "")
            .Replace("&", " and ");
        plain = DigitComma().Replace(plain, "");

        var normalized = Separators().Replace(plain, " ").Trim().ToUpperInvariant();
        normalized = LeadingThe().Replace(normalized, "");
        normalized = InstallmentNumber().Replace(normalized, static match =>
            int.TryParse(match.Value, out var number) && number is >= 2 and <= 20
                ? Numerals[number - 2]
                : match.Value);
        return normalized;
    }

    /// <summary>
    /// Returns the priority rank of a game's platform (0 = highest priority).
    /// Unlisted platforms such as Custom rank after all configured launchers.
    /// </summary>
    public static int GetPriorityRank(DetectedGame game, IReadOnlyList<string> normalizedOrder)
    {
        var platform = PlatformOf(game);
        for (int i = 0; i < normalizedOrder.Count; i++)
        {
            if (string.Equals(normalizedOrder[i], platform, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return normalizedOrder.Count;
    }

    private static bool HasLaunchAction(DetectedGame game) =>
        !string.IsNullOrWhiteSpace(game.ExePath) || !string.IsNullOrWhiteSpace(game.InstallExe);

    /// <summary>
    /// Chooses the single winning version from a duplicate group deterministically,
    /// independent of discovery or load order. Launchable copies always beat unlaunchable ones.
    /// </summary>
    public static DetectedGame SelectWinner(IEnumerable<DetectedGame> group, IReadOnlyList<string> normalizedOrder) =>
        group.OrderByDescending(HasLaunchAction)
            .ThenBy(g => GetPriorityRank(g, normalizedOrder))
            .ThenByDescending(g => g.IsInstalled)
            .ThenByDescending(g => g.IsInstalling)
            .ThenBy(PlatformOf, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.SourceId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Id)
            .First();

    /// <summary>
    /// Applies priority-based Select All across the given visible/eligible games.
    /// Returns only the games whose <see cref="DetectedGame.IsSelected"/> value changed.
    /// </summary>
    public static List<DetectedGame> ApplySelectAll(IEnumerable<DetectedGame> games, IEnumerable<string>? priorityOrder)
    {
        var normalized = AppSettings.NormalizeLauncherPriority(priorityOrder);
        var list = games.ToList();
        var winners = new HashSet<DetectedGame>(ReferenceEqualityComparer.Instance);

        foreach (var group in list.GroupBy(GetDuplicateKey, StringComparer.Ordinal))
        {
            if (group.Key.Length == 0)
            {
                foreach (var game in group) winners.Add(game);
                continue;
            }
            winners.Add(SelectWinner(group, normalized));
        }

        var changed = new List<DetectedGame>();
        foreach (var game in list)
        {
            bool shouldSelect = winners.Contains(game);
            if (game.IsSelected != shouldSelect)
            {
                game.IsSelected = shouldSelect;
                changed.Add(game);
            }
        }
        return changed;
    }

    /// <summary>
    /// For duplicate groups that currently have more than one selected game, keeps only
    /// the highest-priority selected version and unchecks the rest. Never selects unchecked games.
    /// </summary>
    public static List<DetectedGame> ResolveSelectedDuplicates(IEnumerable<DetectedGame> games, IEnumerable<string>? priorityOrder)
    {
        var normalized = AppSettings.NormalizeLauncherPriority(priorityOrder);
        var changed = new List<DetectedGame>();

        foreach (var group in games.Where(g => g.IsSelected).GroupBy(GetDuplicateKey, StringComparer.Ordinal))
        {
            if (group.Key.Length == 0) continue;
            var selected = group.ToList();
            if (selected.Count <= 1) continue;

            var winner = SelectWinner(selected, normalized);
            foreach (var game in selected)
            {
                if (!ReferenceEquals(game, winner) && game.IsSelected)
                {
                    game.IsSelected = false;
                    changed.Add(game);
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// Initializes duplicate-aware selection for newly discovered games during reconciliation.
    /// Existing games are never modified, and new games already marked unselected (e.g. review flags) stay unselected.
    /// </summary>
    public static void ApplyToNewGames(
        IEnumerable<DetectedGame> allGames,
        IReadOnlySet<DetectedGame> newGames,
        IEnumerable<string>? priorityOrder,
        bool includeUninstalled,
        Func<DetectedGame, bool>? isEligible = null)
    {
        if (newGames.Count == 0) return;
        var normalized = AppSettings.NormalizeLauncherPriority(priorityOrder);
        bool Eligible(DetectedGame g) => (g.IsInstalled || (includeUninstalled && g.IsOwned)) && (isEligible?.Invoke(g) ?? true);

        foreach (var group in allGames.Where(Eligible).GroupBy(GetDuplicateKey, StringComparer.Ordinal))
        {
            if (group.Key.Length == 0) continue;
            var members = group.ToList();
            var groupNew = members.Where(newGames.Contains).ToList();
            if (groupNew.Count == 0) continue;

            // Preserve any existing launchable selected game in the duplicate group and avoid adding a duplicate.
            bool existingSelected = members.Any(g => !newGames.Contains(g) && g.IsSelected && HasLaunchAction(g));
            if (existingSelected)
            {
                foreach (var game in groupNew) game.IsSelected = false;
                continue;
            }

            var autoSelectable = groupNew.Where(g => g.IsSelected).ToList();
            if (autoSelectable.Count <= 1) continue;

            var winner = SelectWinner(autoSelectable, normalized);
            foreach (var game in autoSelectable)
            {
                if (!ReferenceEquals(game, winner)) game.IsSelected = false;
            }
        }
    }
}
