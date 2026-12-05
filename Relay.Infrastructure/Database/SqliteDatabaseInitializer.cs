using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

public sealed class SqliteDatabaseInitializer(AppDataPaths paths) : IDatabaseInitializer
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        paths.EnsureDirectories();

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS Games (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                InstallPath TEXT NOT NULL,
                Platform TEXT NOT NULL DEFAULT 'Nieznana',
                IconPath TEXT NULL,
                Version TEXT NULL,
                ExecutablePath TEXT NULL,
                SourceAppId TEXT NULL,
                ProfileId TEXT NULL,
                EngineName TEXT NOT NULL DEFAULT 'Nieznany',
                EngineScore INTEGER NOT NULL DEFAULT 0,
                EngineStatus TEXT NOT NULL DEFAULT 'NK',
                AddedAt TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Mods (
                Id TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                Name TEXT NOT NULL,
                Version TEXT NULL,
                ArchivePath TEXT NULL,
                AddedAt TEXT NOT NULL,
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS Settings (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS RelayShieldScans (
                Id TEXT NOT NULL PRIMARY KEY,
                TargetPath TEXT NOT NULL,
                TargetName TEXT NOT NULL,
                Status TEXT NOT NULL,
                ExitCode INTEGER NOT NULL,
                Output TEXT NOT NULL,
                Sha256 TEXT NOT NULL,
                Size INTEGER NOT NULL,
                AntivirusSignatureVersion TEXT NULL,
                DetectedThreatsJson TEXT NOT NULL,
                WasQuarantined INTEGER NOT NULL,
                ThreatCount INTEGER NOT NULL DEFAULT 0,
                ScannedAt TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS DeploymentRegistry (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                FileName TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                DestinationPath TEXT NOT NULL,
                Method TEXT NOT NULL,
                Sha256 TEXT NOT NULL,
                Size INTEGER NOT NULL,
                DeployedAt TEXT NOT NULL,
                PRIMARY KEY (ModId, DestinationPath)
            );
            CREATE TABLE IF NOT EXISTS InstallTransactions (
                TransactionId TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                GameName TEXT NOT NULL,
                ModId TEXT NOT NULL,
                ModName TEXT NOT NULL,
                InstallPath TEXT NOT NULL,
                PreviousRegistryJson TEXT NOT NULL,
                State TEXT NOT NULL,
                ErrorMessage TEXT NULL,
                StartedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS InstallTransactionFiles (
                Id TEXT NOT NULL PRIMARY KEY,
                TransactionId TEXT NOT NULL,
                Sequence INTEGER NOT NULL,
                SourcePath TEXT NOT NULL,
                DestinationPath TEXT NOT NULL,
                SourceSha256 TEXT NOT NULL,
                OriginalExisted INTEGER NOT NULL,
                OriginalBackupPath TEXT NULL,
                OriginalBackupSha256 TEXT NOT NULL,
                OriginalBackupSize INTEGER NOT NULL,
                StagingPath TEXT NOT NULL,
                CreatedDirectoriesJson TEXT NOT NULL,
                State TEXT NOT NULL,
                Method TEXT NOT NULL,
                FOREIGN KEY (TransactionId) REFERENCES InstallTransactions (TransactionId),
                UNIQUE (TransactionId, Sequence)
            );
            CREATE TABLE IF NOT EXISTS ModDependencyGraphSources (
                GameId TEXT NOT NULL,
                SourceModId TEXT NOT NULL,
                ContentSha256 TEXT NOT NULL,
                AnalysisStatus TEXT NOT NULL,
                AnalyzedAt TEXT NULL,
                DiagnosticsJson TEXT NOT NULL,
                DeclarationsSha256 TEXT NOT NULL,
                PRIMARY KEY (GameId, SourceModId),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (SourceModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModDependencyGraphDeclarations (
                GameId TEXT NOT NULL,
                SourceModId TEXT NOT NULL,
                DeclarationIndex INTEGER NOT NULL,
                DeclarationJson TEXT NOT NULL,
                PRIMARY KEY (GameId, SourceModId, DeclarationIndex),
                FOREIGN KEY (GameId, SourceModId)
                    REFERENCES ModDependencyGraphSources (GameId, SourceModId) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModDependencyCheckResults (
                GameId TEXT NOT NULL,
                SourceModId TEXT NOT NULL,
                ResultsJson TEXT NOT NULL,
                CheckedAt TEXT NOT NULL,
                PRIMARY KEY (GameId, SourceModId),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (SourceModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModLoadOrderResults (
                GameId TEXT NOT NULL PRIMARY KEY,
                ResultJson TEXT NOT NULL,
                EvaluatedAt TEXT NOT NULL,
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModCompatibilityResults (
                GameId TEXT NOT NULL PRIMARY KEY,
                ResultJson TEXT NOT NULL,
                EvaluatedAt TEXT NOT NULL,
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS DependencyNotifications (
                Id TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                PayloadJson TEXT NOT NULL,
                Signature TEXT NOT NULL,
                IsActive INTEGER NOT NULL,
                IsRead INTEGER NOT NULL,
                FirstSeenAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_DependencyNotifications_Game
                ON DependencyNotifications (GameId);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        await using (var transaction = connection.BeginTransaction())
        {
            await using var cleanup = connection.CreateCommand();
            cleanup.Transaction = transaction;
            cleanup.CommandText = """
                DELETE FROM DependencyNotifications
                WHERE json_extract(PayloadJson, '$.loadOrderIssue.kind') = $cannotDetermine
                   OR (json_extract(PayloadJson, '$.result.kind') = $analysisKind
                       AND json_extract(PayloadJson, '$.result.status') = $unknownCheck
                       AND json_extract(PayloadJson, '$.result.analysisStatus')
                           IN ($notAnalyzed, $analyzing, $unknownAnalysis));
                DELETE FROM ModCompatibilityResults
                WHERE GameId IN (
                    SELECT GameId FROM ModLoadOrderResults
                    WHERE COALESCE(json_extract(ResultJson, '$.evaluationVersion'), 0) < $orderVersion
                );
                DELETE FROM ModLoadOrderResults
                WHERE COALESCE(json_extract(ResultJson, '$.evaluationVersion'), 0) < $orderVersion;
                """;
            cleanup.Parameters.AddWithValue("$cannotDetermine", (int)ModLoadOrderIssueKind.CannotDetermine);
            cleanup.Parameters.AddWithValue("$analysisKind", (int)ModDependencyKind.Analysis);
            cleanup.Parameters.AddWithValue("$unknownCheck", (int)ModDependencyCheckStatus.Unknown);
            cleanup.Parameters.AddWithValue("$notAnalyzed", (int)ModDependencyAnalysisStatus.NotAnalyzed);
            cleanup.Parameters.AddWithValue("$analyzing", (int)ModDependencyAnalysisStatus.Analyzing);
            cleanup.Parameters.AddWithValue("$unknownAnalysis", (int)ModDependencyAnalysisStatus.Unknown);
            cleanup.Parameters.AddWithValue("$orderVersion", ModLoadOrderRecord.CurrentEvaluationVersion);
            await cleanup.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await AddColumnIfMissingAsync(connection, "Games", "Platform",
            "ALTER TABLE Games ADD COLUMN Platform TEXT NOT NULL DEFAULT 'Nieznana';", cancellationToken);
        await AddColumnIfMissingAsync(connection, "Games", "IconPath",
            "ALTER TABLE Games ADD COLUMN IconPath TEXT NULL;", cancellationToken);
        await AddColumnIfMissingAsync(connection, "Games", "Version",
            "ALTER TABLE Games ADD COLUMN Version TEXT NULL;", cancellationToken);
        await AddColumnIfMissingAsync(connection, "Games", "ExecutablePath",
            "ALTER TABLE Games ADD COLUMN ExecutablePath TEXT NULL;", cancellationToken);
        await AddColumnIfMissingAsync(connection, "Games", "SourceAppId",
            "ALTER TABLE Games ADD COLUMN SourceAppId TEXT NULL;", cancellationToken);
        await AddColumnIfMissingAsync(connection, "Games", "EngineName",
            "ALTER TABLE Games ADD COLUMN EngineName TEXT NOT NULL DEFAULT 'Nieznany';", cancellationToken);
        await AddColumnIfMissingAsync(connection, "Games", "EngineScore",
            "ALTER TABLE Games ADD COLUMN EngineScore INTEGER NOT NULL DEFAULT 0;", cancellationToken);
        await AddColumnIfMissingAsync(connection, "Games", "EngineStatus",
            "ALTER TABLE Games ADD COLUMN EngineStatus TEXT NOT NULL DEFAULT 'NK';", cancellationToken);
        foreach (var (column, definition) in new (string, string)[]
        {
            ("ArchiveSize", "INTEGER NOT NULL DEFAULT 0"),
            ("Format", "TEXT NOT NULL DEFAULT 'Nieznany'"),
            ("ModType", "TEXT NOT NULL DEFAULT 'Nierozpoznany'"),
            ("Status", "TEXT NOT NULL DEFAULT 'NIEZAINSTALOWANY'"),
            ("CopiedFilesJson", "TEXT NULL"),
            ("BackupFilesJson", "TEXT NULL"),
            ("DeploymentFilesJson", "TEXT NULL"),
            ("DeploymentMethod", "TEXT NOT NULL DEFAULT 'Nieznana'"),
            ("ErrorMessage", "TEXT NULL"),
            ("IdentityJson", "TEXT NULL")
        })
        {
            await AddColumnIfMissingAsync(connection, "Mods", column,
                $"ALTER TABLE Mods ADD COLUMN {column} {definition};", cancellationToken);
        }
        await AddColumnIfMissingAsync(
            connection,
            "RelayShieldScans",
            "ThreatCount",
            "ALTER TABLE RelayShieldScans ADD COLUMN ThreatCount INTEGER NOT NULL DEFAULT 0;",
            cancellationToken);

        await SqliteModDependencyGraphStore.BackfillMissingSourcesAsync(connection, cancellationToken);
        await InitializeShieldDatabaseAsync(paths, cancellationToken);
    }

    private static async Task InitializeShieldDatabaseAsync(
        AppDataPaths paths,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.ShieldDirectory);

        var shieldBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = paths.ShieldDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        await using var shieldConnection = new SqliteConnection(shieldBuilder);
        await shieldConnection.OpenAsync(cancellationToken);

        await using var shieldCommand = shieldConnection.CreateCommand();
        shieldCommand.CommandText = """
            CREATE TABLE IF NOT EXISTS RelayShieldScans (
                Id TEXT NOT NULL PRIMARY KEY,
                TargetPath TEXT NOT NULL,
                TargetName TEXT NOT NULL,
                Status TEXT NOT NULL,
                ExitCode INTEGER NOT NULL,
                Output TEXT NOT NULL,
                Sha256 TEXT NOT NULL,
                Size INTEGER NOT NULL,
                AntivirusSignatureVersion TEXT NULL,
                DetectedThreatsJson TEXT NOT NULL,
                WasQuarantined INTEGER NOT NULL,
                ThreatCount INTEGER NOT NULL DEFAULT 0,
                Severity TEXT NOT NULL DEFAULT 'Nie podano przez Defendera',
                DefenderAction TEXT NOT NULL DEFAULT 'Nie podano w komunikacie Defendera',
                Reason TEXT NOT NULL DEFAULT 'Nie podano w komunikacie Defendera',
                ScannedAt TEXT NOT NULL,
                GameId TEXT NULL,
                ModId TEXT NULL
            );
            """;
        await shieldCommand.ExecuteNonQueryAsync(cancellationToken);

        await AddShieldReportColumnsAsync(shieldConnection, cancellationToken);
        await MigrateRelayShieldHistoryAsync(paths, shieldConnection, cancellationToken);
    }

    private static async Task AddShieldReportColumnsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        foreach (var (column, definition) in new (string, string)[]
        {
            ("Severity", "TEXT NOT NULL DEFAULT 'Nie podano przez Defendera'"),
            ("DefenderAction", "TEXT NOT NULL DEFAULT 'Nie podano w komunikacie Defendera'"),
            ("Reason", "TEXT NOT NULL DEFAULT 'Nie podano w komunikacie Defendera'"),
            ("GameId", "TEXT NULL"),
            ("ModId", "TEXT NULL")
        })
        {
            await AddColumnIfMissingAsync(connection, "RelayShieldScans", column,
                $"ALTER TABLE RelayShieldScans ADD COLUMN {column} {definition};",
                cancellationToken);
        }
    }

    private static async Task MigrateRelayShieldHistoryAsync(
        AppDataPaths paths,
        SqliteConnection shieldConnection,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(paths.DatabasePath))
            return;

        var relayBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();

        await using var relayConnection = new SqliteConnection(relayBuilder);
        await relayConnection.OpenAsync(cancellationToken);

        await using var tableCommand = relayConnection.CreateCommand();
        tableCommand.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'RelayShieldScans';";
        if (Convert.ToInt32(await tableCommand.ExecuteScalarAsync(cancellationToken)) == 0)
            return;

        await using var selectCommand = relayConnection.CreateCommand();
        selectCommand.CommandText = """
            SELECT Id, TargetPath, TargetName, Status, ExitCode, Output, Sha256, Size,
                   AntivirusSignatureVersion, DetectedThreatsJson, WasQuarantined, ThreatCount, ScannedAt
            FROM RelayShieldScans;
            """;
        await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            await using var insertCommand = shieldConnection.CreateCommand();
            insertCommand.CommandText = """
                INSERT OR IGNORE INTO RelayShieldScans
                    (Id, TargetPath, TargetName, Status, ExitCode, Output, Sha256, Size,
                     AntivirusSignatureVersion, DetectedThreatsJson, WasQuarantined, ThreatCount, ScannedAt)
                VALUES
                    ($id, $targetPath, $targetName, $status, $exitCode, $output, $sha256, $size,
                     $signatureVersion, $threatsJson, $wasQuarantined, $threatCount, $scannedAt);
                """;
            insertCommand.Parameters.AddWithValue("$id", reader.GetString(0));
            insertCommand.Parameters.AddWithValue("$targetPath", reader.GetString(1));
            insertCommand.Parameters.AddWithValue("$targetName", reader.GetString(2));
            insertCommand.Parameters.AddWithValue("$status", reader.GetString(3));
            insertCommand.Parameters.AddWithValue("$exitCode", reader.GetInt32(4));
            insertCommand.Parameters.AddWithValue("$output", reader.GetString(5));
            insertCommand.Parameters.AddWithValue("$sha256", reader.GetString(6));
            insertCommand.Parameters.AddWithValue("$size", reader.GetInt64(7));
            insertCommand.Parameters.AddWithValue("$signatureVersion",
                reader.IsDBNull(8) ? DBNull.Value : reader.GetString(8));
            insertCommand.Parameters.AddWithValue("$threatsJson",
                reader.IsDBNull(9) ? "[]" : reader.GetString(9));
            insertCommand.Parameters.AddWithValue("$wasQuarantined", reader.GetInt64(10));
            insertCommand.Parameters.AddWithValue("$threatCount",
                reader.IsDBNull(11) ? 0 : reader.GetInt32(11));
            insertCommand.Parameters.AddWithValue("$scannedAt", reader.GetString(12));
            await insertCommand.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task AddColumnIfMissingAsync(
        SqliteConnection connection,
        string table,
        string column,
        string alterStatement,
        CancellationToken cancellationToken)
    {
        await using var columnsCommand = connection.CreateCommand();
        columnsCommand.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await columnsCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.DisposeAsync();
        await using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = alterStatement;
        await alterCommand.ExecuteNonQueryAsync(cancellationToken);
    }
}
