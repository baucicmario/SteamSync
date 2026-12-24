using Microsoft.Data.Sqlite;
using System.Runtime.CompilerServices;
using SteamSync.Core.Models;
using SteamSync.Core.Utilities;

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
    public List<DetectedGame> GetAll() => GetAll(track: true);

    private List<DetectedGame> GetAll(bool track)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Games ORDER BY Title";
        return ReadGames(cmd, track);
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
        IReadOnlyCollection<string>? incomplete = null, Action<string>? report = null,
        bool prioritiseLaunchers = false, IReadOnlyList<string>? launcherPriority = null,
        bool includeUninstalled = false, Func<DetectedGame, bool>? includeInPriority = null)
    {
        using var tx = _db.Connection.BeginTransaction();
        var library = GetAll(track: false);
        var products = library.Where(g => g.SourceId.Length > 0)
            .ToDictionary(Key, StringComparer.OrdinalIgnoreCase);
        var legacy = library.Where(g => g.SourceId.Length == 0).ToList();
        var ids = new HashSet<uint>();
        foreach (var existing in library)
            if (existing.SteamAppId != 0 && !ids.Add(existing.SteamAppId))
                throw new InvalidDataException($"Multiple saved products have shortcut ID {existing.SteamAppId}. Review the library before scanning.");
        var changes = new List<DetectedGame>();
        var seen = new HashSet<int>();
        var newGames = new HashSet<DetectedGame>(ReferenceEqualityComparer.Instance);
        var unique = new Dictionary<string, DetectedGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in observations)
        {
            Identify(game);
            var key = Key(game);
            if (unique.TryGetValue(key, out var prior))
            {
                report?.Invoke($"Duplicate observation for {game.SourcePlatform} product {game.SourceId}.");
                static int Rank(DetectedGame g) => g.IsInstalled ? 2 : g.IsInstalling ? 1 : 0;
                if (Rank(prior) >= Rank(game)) continue;
            }
            unique[key] = game;
        }
        var incoming = unique.Values.ToList();
        bool Complete(string scope) => completed.Contains(scope, StringComparer.OrdinalIgnoreCase) &&
            incomplete?.Contains(scope, StringComparer.OrdinalIgnoreCase) != true;
        // A new path is not proof of a move. Keep the prior record and ask for selection
        // before creating a second shortcut for a title missing from the current inventory.
        var customPaths = incoming.Where(g => g.SourcePlatform == "Custom")
            .Select(g => g.SourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingCustomTitles = library.Where(g => g.SourcePlatform == "Custom" && g.IsInstalled &&
                Complete(g.SourceScope) && !customPaths.Contains(g.SourceId))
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
                game.AutoVR = old.AutoVR;
                game.IconPath ??= old.IconPath;
                game.SteamGridDbId = old.SteamGridDbId ?? game.SteamGridDbId;
                game.OfficialSteamAppId = old.OfficialSteamAppId ?? game.OfficialSteamAppId;
                game.MatchChecked = old.MatchChecked;
                game.StoreChecked = old.StoreChecked;
                VrDetectionUtility.Refresh(game, detectorEvidence: game.IsVR);
                game.NeedsMatchReview = old.NeedsMatchReview;
                game.RetryAfterUtc = old.RetryAfterUtc;
                game.ArtworkCached = old.ArtworkCached;
            }
            else
            {
                if (game.Id != 0)
                    throw new InvalidDataException("A new product cannot reuse an existing library row.");
                if (game.SteamAppId != 0 && !ids.Add(game.SteamAppId))
                    throw new InvalidDataException($"Shortcut ID {game.SteamAppId} is already assigned to another product.");
                if (game.IsVR) game.AutoVR = true;
                if (game.SourcePlatform == "Custom" && missingCustomTitles.Contains(game.SourceTitle))
                {
                    game.IsSelected = false;
                    game.NeedsMatchReview = true;
                    report?.Invoke($"Possible folder move for '{game.Title}'. Check {game.SourceId} before selecting. Previous record retained.");
                }
                newGames.Add(game);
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
            changes.Add(game);
        }

        foreach (var old in library)
        {
            if (seen.Contains(old.Id) || !old.IsInstalled && !old.IsInstalling ||
                !Complete(old.SourceScope)) continue;
            old.IsInstalled = old.IsInstalling = false;
            old.ExePath = old.InstallExe;
            old.StartDir = Path.GetDirectoryName(old.InstallExe);
            old.LaunchArguments = old.InstallArguments;
            changes.Add(old);
        }

        if (prioritiseLaunchers && newGames.Count > 0)
        {
            var currentLibrary = incoming.Concat(library.Where(old => !seen.Contains(old.Id)));
            GamePrioritizer.ApplyToNewGames(currentLibrary, newGames, launcherPriority, includeUninstalled, includeInPriority);
        }

        WriteBatch(changes, tx);
        tx.Commit();
        foreach (var game in changes) Remember(game);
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
            (Same(old.ExePath, candidate.ExePath) && (old.IsInstalled || !string.IsNullOrWhiteSpace(old.LaunchArguments)) &&
                (string.Equals(old.LaunchArguments, candidate.LaunchArguments, StringComparison.OrdinalIgnoreCase) ||
                 Same(candidate.Platform, "GOG") && !string.IsNullOrEmpty(candidate.SourceId) &&
                 SameTrimmed(old.LaunchArguments, candidate.SourceId)) ||
             Same(candidate.Platform, "Ubisoft") && !string.IsNullOrEmpty(candidate.SourceId) &&
                (SameTrimmed(old.LaunchArguments, $"uplay://launch/{candidate.SourceId}/0") ||
                 SameTrimmed(old.LaunchArguments, $"uplay://install/{candidate.SourceId}")) ||
             SameTrimmed(old.LaunchArguments, candidate.InstallArguments) && Same(old.Title, candidate.Title) ||
             !old.IsInstalled && Same(old.Title, candidate.Title) && SameTrimmed(old.LaunchArguments, candidate.SourceId));
        var matches = legacy.Where(old => Compatible(old, game)).Take(2).ToList();
        return matches.Count == 1 && candidates.Count(c => Compatible(matches[0], c)) == 1 ? matches[0] : null;
    }

    public void SavePreferences(IEnumerable<(int Id, bool Selected, bool? VR)> rows)
    {
        using var tx = _db.Connection.BeginTransaction();
        using var command = _db.Connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE Games SET IsSelected=@selected, ManualVR=@vr,
                IsVR=coalesce(@vr, CASE WHEN ManualVR IS NOT NULL THEN AutoVR END, IsVR)
            WHERE Id=@id AND (IsSelected, ManualVR) IS NOT (@selected, @vr)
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

    // Detached UI rows outlive their connection. Keep their baseline only while the
    // row is alive, without attaching a connection or persistence fields to the model.
    private static readonly ConditionalWeakTable<DetectedGame, object?[]> Originals = new();
    private static readonly string[] Names = Columns.Split(", ");
    private static readonly string[] MediaColumns =
    [
        "IsVR", "AutoVR", "OfficialSteamAppId", "SteamGridDbId", "StoreChecked",
        "MatchChecked", "NeedsMatchReview", "RetryAfterUtc", "ArtworkCached", "LastSynced"
    ];

    private static void Remember(DetectedGame game) => Originals.AddOrUpdate(game, Values(game));

    public void SaveMany(IEnumerable<DetectedGame> games) => SaveDetached(games.ToList(), false);

    internal int SaveMediaResults(List<DetectedGame> games) => SaveDetached(games, true);

    private int SaveDetached(List<DetectedGame> games, bool mediaOnly)
    {
        using var tx = _db.Connection.BeginTransaction();
        using var update = _db.Connection.CreateCommand();
        update.Transaction = tx;
        var fields = mediaOnly ? MediaColumns : Names;
        // A queued UI preference may already have reached SQLite. Accept the submitted
        // value in that case, but never let a stale snapshot undo a concurrent change.
        var guards = Names.Select(n => !mediaOnly && n is "ManualVR" or "IsVR" or "IsSelected"
            ? $"({n} IS @old{n} OR {n} IS @{n})" : $"{n} IS @old{n}");
        update.CommandText = $"""
            UPDATE Games SET {string.Join(", ", fields.Select(n => $"{n}=@{n}"))}, UpdatedAt=datetime('now')
            WHERE Id=@Id AND {string.Join(" AND ", guards)}
            """;
        var id = update.Parameters.Add("@Id", SqliteType.Integer);
        var original = Names.Select(n => update.Parameters.AddWithValue("@old" + n, DBNull.Value)).ToArray();
        var submitted = fields.Select(n => (Index: Array.IndexOf(Names, n),
            Parameter: update.Parameters.AddWithValue("@" + n, DBNull.Value))).ToArray();
        var inserts = new List<DetectedGame>();
        var saved = new List<(DetectedGame Game, object?[] Values)>();
        foreach (var game in games)
        {
            if (game.Id == 0)
            {
                if (mediaOnly) throw new InvalidOperationException("Cannot enrich an unsaved product.");
                inserts.Add(game);
                continue;
            }
            if (!Originals.TryGetValue(game, out var baseline))
                throw new InvalidOperationException("Reload the library entry before editing it.");
            var values = Values(game);
            if (!submitted.Any(f => !Equals(values[f.Index], baseline[f.Index]))) continue;
            id.Value = game.Id;
            for (int i = 0; i < original.Length; i++) original[i].Value = baseline[i] ?? DBNull.Value;
            foreach (var field in submitted) field.Parameter.Value = values[field.Index] ?? DBNull.Value;
            if (update.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Library data changed during this operation. Reload and retry.");
            if (mediaOnly)
            {
                var merged = (object?[])baseline.Clone();
                foreach (var field in submitted) merged[field.Index] = values[field.Index];
                values = merged;
            }
            saved.Add((game, values));
        }
        if (inserts.Count > 0) WriteBatch(inserts, tx);
        tx.Commit();
        foreach (var (game, values) in saved) Originals.AddOrUpdate(game, values);
        foreach (var game in inserts) Remember(game);
        return saved.Count + inserts.Count;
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

    private static List<DetectedGame> ReadGames(SqliteCommand cmd, bool track = true)
    {
        static DateTime? ReadDate(object value) => value is string text && DateTime.TryParse(text,
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind,
            out var parsed) ? parsed : null;
        var games = new List<DetectedGame>();
        using var reader = cmd.ExecuteReader();
        var synced = Array.IndexOf(Names, "LastSynced");
        var retry = Array.IndexOf(Names, "RetryAfterUtc");

        while (reader.Read())
        {
            var game = new DetectedGame
            {
                Id = reader.GetInt32(reader.GetOrdinal("Id")),
                Title = reader["Title"] as string ?? "",
                Platform = reader["Platform"] as string ?? "",
                IsOwned = reader["IsOwned"] is long owned && owned != 0,
                IsInstalled = reader["IsInstalled"] is long installed && installed != 0,
                ExePath = reader.IsDBNull(reader.GetOrdinal("ExePath")) ? null : reader.GetString(reader.GetOrdinal("ExePath")),
                StartDir = reader.IsDBNull(reader.GetOrdinal("StartDir")) ? null : reader.GetString(reader.GetOrdinal("StartDir")),
                LaunchArguments = reader.IsDBNull(reader.GetOrdinal("LaunchArguments")) ? null : reader.GetString(reader.GetOrdinal("LaunchArguments")),
                SteamAppId = reader["SteamAppId"] is long appId ? (uint)appId : 0,
                SteamGridDbId = reader.IsDBNull(reader.GetOrdinal("SteamGridDbId")) ? null : reader.GetInt32(reader.GetOrdinal("SteamGridDbId")),
                ArtworkCached = reader["ArtworkCached"] is long cached && cached != 0,
                IconPath = reader.IsDBNull(reader.GetOrdinal("IconPath")) ? null : reader.GetString(reader.GetOrdinal("IconPath")),
                LastSynced = ReadDate(reader["LastSynced"]),
                IsVR = reader["IsVR"] is long vr && vr != 0,
                OfficialSteamAppId = reader.IsDBNull(reader.GetOrdinal("OfficialSteamAppId")) ? null : (uint)reader.GetInt64(reader.GetOrdinal("OfficialSteamAppId")),
                SourcePlatform = reader["SourcePlatform"] as string ?? "",
                SourceId = reader["SourceId"] as string ?? "",
                SourceScope = reader["SourceScope"] as string ?? "",
                SourceTitle = reader["SourceTitle"] as string ?? "",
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
                RetryAfterUtc = ReadDate(reader["RetryAfterUtc"]),
                MatchChecked = (long)reader["MatchChecked"] != 0,
                StoreChecked = (long)reader["StoreChecked"] != 0,
                PlayExeOverride = reader["PlayExeOverride"] as string,
                PlayDirOverride = reader["PlayDirOverride"] as string,
                PlayArgumentsOverride = reader["PlayArgumentsOverride"] as string,
            };
            if (track)
            {
                // Compare exact stored text even for malformed or non-roundtrip legacy dates.
                var baseline = Values(game);
                baseline[synced] = reader["LastSynced"] as string;
                baseline[retry] = reader["RetryAfterUtc"] as string;
                Originals.Add(game, baseline);
            }
            games.Add(game);
        }
        return games;
    }
}
