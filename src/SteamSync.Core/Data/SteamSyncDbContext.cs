using Microsoft.Data.Sqlite;
using SteamSync.Core.Models;

namespace SteamSync.Core.Data;

/// <summary>
/// Lightweight SQLite database context using Microsoft.Data.Sqlite directly.
/// Stores game tracking data at %AppData%\SteamSync\steamsync.db.
/// </summary>
public class SteamSyncDbContext : IDisposable
{
    private readonly SqliteConnection _connection;

    public SteamSyncDbContext(string? dbPath = null)
    {
        dbPath ??= AppSettings.GetDatabaseFilePath();
        if (!string.Equals(dbPath, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        }
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Pooling = false
        }.ToString());
        try
        {
            _connection.Open();
            EnsureSchema();
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    private void EnsureSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(cmd.ExecuteScalar());
        if (version > 2) throw new InvalidDataException($"Unsupported SteamSync database version {version}.");
        if (version == 2) return;

        using var migration = _connection.BeginTransaction();
        cmd.Transaction = migration;
        // Another opener may have completed the migration while we waited for the writer.
        version = Convert.ToInt32(cmd.ExecuteScalar());
        if (version > 2) throw new InvalidDataException($"Unsupported SteamSync database version {version}.");
        if (version == 2) return;
        if (version == 0) CreateOrUpgradeLegacy(cmd);
        // Retry prior unresolved matches once with the improved matcher. No user mapping is reset.
        cmd.CommandText = """
            ALTER TABLE Games ADD COLUMN ManualInstall INTEGER NOT NULL DEFAULT 0;
            UPDATE Games SET MatchChecked=0
            WHERE MatchChecked=1 AND SteamGridDbId IS NULL AND ManualMatchId IS NULL;
            PRAGMA user_version=2;
            """;
        cmd.ExecuteNonQuery();
        migration.Commit();
    }

    private static void CreateOrUpgradeLegacy(SqliteCommand cmd)
    {
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS Games (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Title TEXT NOT NULL,
                Platform TEXT NOT NULL,
                IsOwned INTEGER NOT NULL DEFAULT 0,
                IsInstalled INTEGER NOT NULL DEFAULT 0,
                ExePath TEXT,
                StartDir TEXT,
                LaunchArguments TEXT,
                SteamAppId INTEGER NOT NULL DEFAULT 0,
                SteamGridDbId INTEGER,
                ArtworkCached INTEGER NOT NULL DEFAULT 0,
                IconPath TEXT,
                LastSynced TEXT,
                CreatedAt TEXT NOT NULL DEFAULT (datetime('now')),
                UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')),
                IsVR INTEGER NOT NULL DEFAULT 0,
                OfficialSteamAppId INTEGER
            );

            CREATE INDEX IF NOT EXISTS IX_Games_Title ON Games(Title);
            CREATE INDEX IF NOT EXISTS IX_Games_Platform ON Games(Platform);
            CREATE INDEX IF NOT EXISTS IX_Games_SteamAppId ON Games(SteamAppId);
        ";
        cmd.ExecuteNonQuery();

        // Version zero shipped with and without IsVR / OfficialSteamAppId.
        cmd.CommandText = "PRAGMA table_info(Games)";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) columns.Add(reader.GetString(1));

        string[] required = ["Id", "Title", "Platform", "IsInstalled", "IsOwned", "SteamAppId",
            "ExePath", "StartDir", "LaunchArguments", "SteamGridDbId", "ArtworkCached", "IconPath",
            "LastSynced", "CreatedAt", "UpdatedAt"];
        if (!columns.IsSupersetOf(required))
            throw new InvalidDataException("Unrecognized Games table. Restore a SteamSync database backup.");

        string[] additions =
        [
            "IsVR INTEGER NOT NULL DEFAULT 0", "OfficialSteamAppId INTEGER",
            "SourcePlatform TEXT NOT NULL DEFAULT ''", "SourceId TEXT NOT NULL DEFAULT ''",
            "SourceScope TEXT NOT NULL DEFAULT ''", "SourceTitle TEXT NOT NULL DEFAULT ''",
            "InstallExe TEXT", "InstallArguments TEXT", "IsInstalling INTEGER NOT NULL DEFAULT 0",
            "IsSelected INTEGER NOT NULL DEFAULT 1", "ManualTitle INTEGER NOT NULL DEFAULT 0",
            "ManualLaunch INTEGER NOT NULL DEFAULT 0", "PlayExeOverride TEXT", "PlayDirOverride TEXT",
            "PlayArgumentsOverride TEXT", "ManualVR INTEGER", "AutoVR INTEGER",
            "ManualMatchId INTEGER", "NeedsMatchReview INTEGER NOT NULL DEFAULT 0", "RetryAfterUtc TEXT",
            "MatchChecked INTEGER NOT NULL DEFAULT 0", "StoreChecked INTEGER NOT NULL DEFAULT 0"
        ];
        foreach (var definition in additions)
        {
            if (columns.Contains(definition.Split(' ')[0])) continue;
            cmd.CommandText = $"ALTER TABLE Games ADD COLUMN {definition}";
            cmd.ExecuteNonQuery();
        }

        // Keep possible user titles. First adoption preserves any Steam-side rename.
        cmd.CommandText = """
            UPDATE Games SET Title=coalesce(Title,''), Platform=coalesce(Platform,''),
                IsOwned=coalesce(IsOwned,0), IsInstalled=coalesce(IsInstalled,0),
                SteamAppId=coalesce(SteamAppId,0), ArtworkCached=coalesce(ArtworkCached,0), IsVR=coalesce(IsVR,0),
                SourcePlatform=coalesce(Platform,''), SourceTitle=coalesce(Title,''),
                ManualTitle=CASE WHEN trim(coalesce(Title,'')) <> '' THEN 1 ELSE 0 END,
                ManualVR=CASE WHEN IsVR=1 THEN 1 END WHERE SourceId='';
            CREATE UNIQUE INDEX IX_Games_Product ON Games(SourcePlatform COLLATE NOCASE,
                SourceId COLLATE NOCASE) WHERE SourceId <> '';
            PRAGMA user_version=1;
            """;
        cmd.ExecuteNonQuery();
    }

    public SqliteConnection Connection => _connection;

    public void Dispose() => _connection.Dispose();
}
