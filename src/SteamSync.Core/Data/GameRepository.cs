using Microsoft.Data.Sqlite;
using SteamSync.Core.Models;

namespace SteamSync.Core.Data;

/// <summary>
/// CRUD operations for the Games table in the SQLite database.
/// </summary>
public class GameRepository
{
    private readonly SteamSyncDbContext _db;

    public GameRepository(SteamSyncDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Gets all games from the database.
    /// </summary>
    public List<DetectedGame> GetAll()
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Games ORDER BY Title";
        return ReadGames(cmd);
    }

    /// <summary>
    /// Gets a game by its database ID.
    /// </summary>
    public DetectedGame? GetById(int id)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Games WHERE Id = @Id";
        cmd.Parameters.AddWithValue("@Id", id);
        return ReadGames(cmd).FirstOrDefault();
    }

    /// <summary>
    /// Gets a game by title and platform.
    /// </summary>
    public DetectedGame? GetByTitleAndPlatform(string title, string platform)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Games WHERE Title = @Title AND Platform = @Platform";
        cmd.Parameters.AddWithValue("@Title", title);
        cmd.Parameters.AddWithValue("@Platform", platform);
        return ReadGames(cmd).FirstOrDefault();
    }

    /// <summary>
    /// Gets a game by executable path and platform.
    /// Useful for updating game records when titles are refined or corrected.
    /// </summary>
    public DetectedGame? GetByExePathAndPlatform(string exePath, string platform)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Games WHERE ExePath = @ExePath AND Platform = @Platform";
        cmd.Parameters.AddWithValue("@ExePath", exePath);
        cmd.Parameters.AddWithValue("@Platform", platform);
        return ReadGames(cmd).FirstOrDefault();
    }

    /// <summary>
    /// Gets games that are owned but not currently installed.
    /// </summary>
    public List<DetectedGame> GetUninstalledOwnedGames()
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Games WHERE IsOwned = 1 AND IsInstalled = 0";
        return ReadGames(cmd);
    }

    public void Upsert(DetectedGame game) => UpsertMany([game]);

    public void UpsertMany(IEnumerable<DetectedGame> games) => Reconcile(games, []);

    // A scan is a set of observations. Only complete installation inventories can prove absence.
    public void Reconcile(IEnumerable<DetectedGame> observations, IReadOnlyCollection<string> completed,
        IReadOnlyCollection<string>? incomplete = null, Action<string>? report = null)
    {
        using var tx = _db.Connection.BeginTransaction();
        var library = GetAll();
        var products = library.Where(g => g.SourceId.Length > 0)
            .ToDictionary(Key, StringComparer.OrdinalIgnoreCase);
        var legacy = library.Where(g => g.SourceId.Length == 0).ToList();
        var ids = library.Select(g => g.SteamAppId).Where(id => id != 0).ToHashSet();
        var changes = new List<DetectedGame>();
        var seen = new HashSet<int>();
        var incoming = observations.ToList();
        foreach (var game in incoming) Identify(game);
        // A new path is not proof of a move. Keep the prior record and ask for selection
        // before creating a second shortcut for a title missing from the current inventory.
        var customPaths = incoming.Where(g => g.SourcePlatform == "Custom")
            .Select(g => g.SourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingCustomTitles = library.Where(g => g.SourcePlatform == "Custom" && !customPaths.Contains(g.SourceId))
            .Select(g => g.SourceTitle).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var game in incoming)
        {
            if (!products.TryGetValue(Key(game), out var old) && legacy.Count > 0)
            {
                old = FindLegacy(game, legacy, incoming);
                if (old != null) legacy.Remove(old);
            }
            if (old != null)
            {
                seen.Add(old.Id);
                if ((old.IsInstalled || old.IsInstalling) && !game.IsInstalled && !game.IsInstalling &&
                    incomplete?.Contains(game.SourceScope, StringComparer.OrdinalIgnoreCase) == true)
                    continue;

                game.Id = old.Id;
                game.IsSelected = old.IsSelected;
                game.LastSynced = old.LastSynced;
                game.SteamAppId = old.SteamAppId;
                game.Platform = old.Platform;
                game.ManualTitle = old.ManualTitle;
                if (old.ManualTitle) game.Title = old.Title;
                game.ManualLaunch = old.ManualLaunch;
                game.PlayExeOverride = old.PlayExeOverride;
                game.PlayDirOverride = old.PlayDirOverride;
                game.PlayArgumentsOverride = old.PlayArgumentsOverride;
                if (game.ManualLaunch && game.IsInstalled)
                {
                    game.ExePath = old.PlayExeOverride;
                    game.StartDir = old.PlayDirOverride;
                    game.LaunchArguments = old.PlayArgumentsOverride;
                }
                game.ManualInstall = old.ManualInstall;
                if (old.ManualInstall || string.IsNullOrEmpty(game.InstallExe))
                {
                    game.InstallExe = old.InstallExe;
                    game.InstallArguments = old.InstallArguments;
                }
                if (!game.IsInstalled && !game.IsInstalling && (game.ManualInstall || string.IsNullOrWhiteSpace(game.ExePath)))
                {
                    game.ExePath = game.InstallExe;
                    game.StartDir = Path.GetDirectoryName(game.InstallExe);
                    game.LaunchArguments = game.InstallArguments;
                }
                game.ManualMatchId = old.ManualMatchId;
                game.ManualVR = old.ManualVR;
                game.AutoVR = game.IsVR ? true : old.AutoVR;
                game.IsVR = game.ManualVR ?? game.AutoVR ?? old.IsVR;
                game.IconPath ??= old.IconPath;
                game.SteamGridDbId = old.SteamGridDbId ?? game.SteamGridDbId;
                game.OfficialSteamAppId = old.OfficialSteamAppId ?? game.OfficialSteamAppId;
                game.MatchChecked = old.MatchChecked;
                game.StoreChecked = old.StoreChecked;
                game.NeedsMatchReview = old.NeedsMatchReview;
                game.RetryAfterUtc = old.RetryAfterUtc;
                game.ArtworkCached = old.ArtworkCached;
            }
            else
            {
                if (game.IsVR) game.AutoVR = true;
                if (game.SourcePlatform == "Custom" && missingCustomTitles.Contains(game.SourceTitle))
                {
                    game.IsSelected = false;
                    game.NeedsMatchReview = true;
                    report?.Invoke($"Possible folder move for '{game.Title}'. Check {game.SourceId} before selecting. Previous record retained.");
                }
            }

            if (game.SteamAppId == 0)
            {
                // Initial assignment only. Keep the ID when install state, name or executable changes.
                var target = game.ExePath ?? game.InstallExe ?? Key(game);
                var id = Steam.AppIdGenerator.GenerateShortcutAppId(target, game.Title);
                for (int salt = 1; !ids.Add(id); salt++)
                    id = Steam.AppIdGenerator.GenerateShortcutAppId($"{Key(game)}#{salt}", game.Title);
                game.SteamAppId = id;
            }
            else ids.Add(game.SteamAppId);
            changes.Add(game);
        }

        foreach (var old in library)
        {
            if (seen.Contains(old.Id) || !old.IsInstalled && !old.IsInstalling ||
                !completed.Contains(old.SourceScope, StringComparer.OrdinalIgnoreCase)) continue;
            old.IsInstalled = old.IsInstalling = false;
            old.ExePath = old.InstallExe;
            old.StartDir = Path.GetDirectoryName(old.InstallExe);
            old.LaunchArguments = old.InstallArguments;
            changes.Add(old);
        }

        WriteBatch(changes, tx);
        tx.Commit();
    }

    private static void Identify(DetectedGame game)
    {
        if (game.SourcePlatform.Length == 0) game.SourcePlatform = game.Platform;
        if (game.SourceScope.Length == 0) game.SourceScope = game.SourcePlatform;
        if (game.SourceTitle.Length == 0) game.SourceTitle = game.Title;
        if (game.SourceId.Length == 0)
            game.SourceId = game.ExePath is { Length: > 0 } exe
                ? $"{exe}|{game.LaunchArguments}" : $"unresolved:{game.SourceTitle}|{game.LaunchArguments}";
    }

    private static string Key(DetectedGame game) => $"{game.SourcePlatform}\0{game.SourceId}";

    private static DetectedGame? FindLegacy(DetectedGame game, List<DetectedGame> legacy, List<DetectedGame> candidates)
    {
        static bool Same(string? left, string? right) => !string.IsNullOrEmpty(left) &&
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        static bool SameTrimmed(string? left, string? right) => !string.IsNullOrWhiteSpace(left) &&
            string.Equals(left.Trim('"'), right?.Trim('"'), StringComparison.OrdinalIgnoreCase);
        bool Compatible(DetectedGame old, DetectedGame candidate) =>
            Same(old.SourcePlatform, candidate.Platform) &&
            (Same(old.ExePath, candidate.ExePath) &&
                (string.Equals(old.LaunchArguments, candidate.LaunchArguments, StringComparison.OrdinalIgnoreCase) ||
                 Same(candidate.Platform, "GOG") && !string.IsNullOrEmpty(candidate.SourceId) &&
                 SameTrimmed(old.LaunchArguments, candidate.SourceId)) ||
             Same(candidate.Platform, "Ubisoft") && !string.IsNullOrEmpty(candidate.SourceId) &&
                (SameTrimmed(old.LaunchArguments, $"uplay://launch/{candidate.SourceId}/0") ||
                 SameTrimmed(old.LaunchArguments, $"uplay://install/{candidate.SourceId}")) ||
             SameTrimmed(old.LaunchArguments, candidate.InstallArguments) && Same(old.Title, candidate.Title) ||
             !old.IsInstalled && Same(old.Title, candidate.Title) &&
                (string.IsNullOrWhiteSpace(old.LaunchArguments) ||
                 SameTrimmed(old.LaunchArguments, candidate.SourceId)));
        var matches = legacy.Where(old => Compatible(old, game)).Take(2).ToList();
        return matches.Count == 1 && candidates.Count(c => Compatible(matches[0], c)) == 1 ? matches[0] : null;
    }

    public void SavePreferences(IEnumerable<(int Id, bool Selected, bool? VR)> rows)
    {
        using var tx = _db.Connection.BeginTransaction();
        using var command = _db.Connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE Games SET IsSelected=@selected, ManualVR=@vr, IsVR=coalesce(@vr, IsVR)
            WHERE Id=@id
            """;
        var id = command.Parameters.Add("@id", SqliteType.Integer);
        var selected = command.Parameters.Add("@selected", SqliteType.Integer);
        var vr = command.Parameters.Add("@vr", SqliteType.Integer);
        foreach (var row in rows)
        {
            id.Value = row.Id;
            selected.Value = row.Selected;
            vr.Value = (object?)row.VR ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void Insert(DetectedGame game)
    {
        Identify(game);
        SaveMany([game]);
    }

    public void Update(DetectedGame game) => SaveMany([game]);

    public void SaveMany(IEnumerable<DetectedGame> games)
    {
        using var tx = _db.Connection.BeginTransaction();
        WriteBatch(games, tx);
        tx.Commit();
    }

    /// <summary>
    /// Deletes a game by ID.
    /// </summary>
    public void Delete(int id)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Games WHERE Id = @Id";
        cmd.Parameters.AddWithValue("@Id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Deletes all games from the database.
    /// </summary>
    public void ClearAll()
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Games";
        cmd.ExecuteNonQuery();
    }

    // Keep column order and value projection together. Reuse prepared statements for the batch.
    private const string Columns = "Title, Platform, IsOwned, IsInstalled, ExePath, StartDir, LaunchArguments, " +
        "SteamAppId, SteamGridDbId, ArtworkCached, IconPath, LastSynced, IsVR, OfficialSteamAppId, " +
        "SourcePlatform, SourceId, SourceScope, SourceTitle, InstallExe, InstallArguments, IsInstalling, " +
        "IsSelected, ManualTitle, ManualLaunch, ManualVR, AutoVR, ManualMatchId, NeedsMatchReview, " +
        "RetryAfterUtc, MatchChecked, StoreChecked, PlayExeOverride, PlayDirOverride, PlayArgumentsOverride, ManualInstall";

    private static object?[] Values(DetectedGame g) =>
    [
        g.Title, g.Platform, g.IsOwned, g.IsInstalled, g.ExePath, g.StartDir, g.LaunchArguments,
        (long)g.SteamAppId, g.SteamGridDbId, g.ArtworkCached, g.IconPath, g.LastSynced?.ToString("O"), g.IsVR,
        (long?)g.OfficialSteamAppId, g.SourcePlatform, g.SourceId, g.SourceScope, g.SourceTitle, g.InstallExe,
        g.InstallArguments, g.IsInstalling, g.IsSelected, g.ManualTitle, g.ManualLaunch, g.ManualVR, g.AutoVR,
        g.ManualMatchId, g.NeedsMatchReview, g.RetryAfterUtc?.ToString("O"), g.MatchChecked, g.StoreChecked,
        g.PlayExeOverride, g.PlayDirOverride, g.PlayArgumentsOverride, g.ManualInstall
    ];

    private void WriteBatch(IEnumerable<DetectedGame> games, SqliteTransaction tx)
    {
        using var insert = _db.Connection.CreateCommand();
        using var update = _db.Connection.CreateCommand();
        insert.Transaction = update.Transaction = tx;
        var parameters = Columns.Split(", ").Select(c => "@" + c).ToArray();
        foreach (var p in parameters)
        {
            insert.Parameters.AddWithValue(p, DBNull.Value);
            update.Parameters.AddWithValue(p, DBNull.Value);
        }
        var values = string.Join(", ", parameters);
        insert.CommandText = $"INSERT INTO Games ({Columns}) VALUES ({values}) RETURNING Id";
        update.CommandText = $"""
            UPDATE Games SET ({Columns}) = ({values}), UpdatedAt = datetime('now')
            WHERE Id = @Id AND ({Columns}) IS NOT ({values})
            """;
        update.Parameters.Add("@Id", SqliteType.Integer);
        foreach (var game in games)
        {
            var cmd = game.Id == 0 ? insert : update;
            var fields = Values(game);
            for (int i = 0; i < fields.Length; i++) cmd.Parameters[i].Value = fields[i] ?? DBNull.Value;
            if (game.Id == 0) game.Id = Convert.ToInt32(insert.ExecuteScalar());
            else
            {
                update.Parameters["@Id"].Value = game.Id;
                update.ExecuteNonQuery();
            }
        }
    }

    private static List<DetectedGame> ReadGames(SqliteCommand cmd)
    {
        var games = new List<DetectedGame>();
        using var reader = cmd.ExecuteReader();

        while (reader.Read())
        {
            var game = new DetectedGame
            {
                Id = reader.GetInt32(reader.GetOrdinal("Id")),
                Title = reader.GetString(reader.GetOrdinal("Title")),
                Platform = reader.GetString(reader.GetOrdinal("Platform")),
                IsOwned = reader.GetInt32(reader.GetOrdinal("IsOwned")) != 0,
                IsInstalled = reader.GetInt32(reader.GetOrdinal("IsInstalled")) != 0,
                ExePath = reader.IsDBNull(reader.GetOrdinal("ExePath")) ? null : reader.GetString(reader.GetOrdinal("ExePath")),
                StartDir = reader.IsDBNull(reader.GetOrdinal("StartDir")) ? null : reader.GetString(reader.GetOrdinal("StartDir")),
                LaunchArguments = reader.IsDBNull(reader.GetOrdinal("LaunchArguments")) ? null : reader.GetString(reader.GetOrdinal("LaunchArguments")),
                SteamAppId = (uint)reader.GetInt64(reader.GetOrdinal("SteamAppId")),
                SteamGridDbId = reader.IsDBNull(reader.GetOrdinal("SteamGridDbId")) ? null : reader.GetInt32(reader.GetOrdinal("SteamGridDbId")),
                ArtworkCached = reader.GetInt32(reader.GetOrdinal("ArtworkCached")) != 0,
                IconPath = reader.IsDBNull(reader.GetOrdinal("IconPath")) ? null : reader.GetString(reader.GetOrdinal("IconPath")),
                LastSynced = reader.IsDBNull(reader.GetOrdinal("LastSynced")) ? null : DateTime.Parse(reader.GetString(reader.GetOrdinal("LastSynced")), null, System.Globalization.DateTimeStyles.RoundtripKind),
                IsVR = reader.GetInt32(reader.GetOrdinal("IsVR")) != 0,
                OfficialSteamAppId = reader.IsDBNull(reader.GetOrdinal("OfficialSteamAppId")) ? null : (uint)reader.GetInt64(reader.GetOrdinal("OfficialSteamAppId")),
                SourcePlatform = (string)reader["SourcePlatform"],
                SourceId = (string)reader["SourceId"],
                SourceScope = (string)reader["SourceScope"],
                SourceTitle = (string)reader["SourceTitle"],
                InstallExe = reader["InstallExe"] as string,
                InstallArguments = reader["InstallArguments"] as string,
                IsInstalling = (long)reader["IsInstalling"] != 0,
                IsSelected = (long)reader["IsSelected"] != 0,
                ManualTitle = (long)reader["ManualTitle"] != 0,
                ManualInstall = (long)reader["ManualInstall"] != 0,
                ManualLaunch = (long)reader["ManualLaunch"] != 0,
                ManualVR = reader["ManualVR"] is long valueManualVR ? valueManualVR != 0 : null,
                AutoVR = reader["AutoVR"] is long valueAutoVR ? valueAutoVR != 0 : null,
                ManualMatchId = reader["ManualMatchId"] is long match ? (int)match : null,
                NeedsMatchReview = (long)reader["NeedsMatchReview"] != 0,
                RetryAfterUtc = reader["RetryAfterUtc"] is string retry ? DateTime.Parse(retry, null, System.Globalization.DateTimeStyles.RoundtripKind) : null,
                MatchChecked = (long)reader["MatchChecked"] != 0,
                StoreChecked = (long)reader["StoreChecked"] != 0,
                PlayExeOverride = reader["PlayExeOverride"] as string,
                PlayDirOverride = reader["PlayDirOverride"] as string,
                PlayArgumentsOverride = reader["PlayArgumentsOverride"] as string,
            };
            games.Add(game);
        }
        return games;
    }
}
