using SteamSync.Core.Models;

namespace SteamSync.Core.Detection;

/// <summary>
/// Interface for all game detectors. Each implementation scans a specific source
/// (launcher or custom folder) and returns detected games.
/// </summary>
public interface IGameDetector
{
    /// <summary>Human-readable name of this detector (e.g., "Epic Games", "GOG Galaxy").</summary>
    string Name { get; }

    /// <summary>Platform identifier used in DetectedGame.Platform.</summary>
    string PlatformId { get; }

    /// <summary>
    /// Scans for games and returns all detected titles.
    /// Surface partial reads through DetectorStatus or throw.
    /// A failed scan must not be interpreted as an empty inventory.
    /// </summary>
    Task<IReadOnlyList<DetectedGame>> DetectGamesAsync(CancellationToken cancellationToken = default);
}
