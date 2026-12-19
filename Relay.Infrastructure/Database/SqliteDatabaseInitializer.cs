using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

public sealed class SqliteDatabaseInitializer(AppDataPaths paths) : IDatabaseInitializer
{
    private const int CurrentDatabaseVersion = 1;
    private const int CurrentShieldDatabaseVersion = 1;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        paths.EnsureDirectories();
        var existingDatabase = File.Exists(paths.DatabasePath)
            && new FileInfo(paths.DatabasePath).Length > 0;

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await BackupBeforeMigrationAsync(
            connection,
            paths.DatabasePath,
            paths.BackupsDirectory,
            "relay",
            CurrentDatabaseVersion,
            existingDatabase,
            cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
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
            CREATE TABLE IF NOT EXISTS Bags (
                Id TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                Name TEXT NOT NULL,
                IsActive INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL,
                ModifiedAt TEXT NOT NULL,
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS BagMods (
                BagId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SavedName TEXT NOT NULL,
                SavedVersion TEXT NULL,
                IsActive INTEGER NOT NULL,
                LoadOrder INTEGER NULL,
                ArchiveSha256 TEXT NULL,
                State TEXT NOT NULL DEFAULT 'Available',
                PRIMARY KEY (BagId, ModId),
                FOREIGN KEY (BagId) REFERENCES Bags (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS BagSwitchStates (
                GameId TEXT NOT NULL PRIMARY KEY,
                ActiveBagId TEXT NULL,
                PreviousSnapshotId TEXT NULL,
                UpdatedAt TEXT NOT NULL,
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (ActiveBagId) REFERENCES Bags (Id) ON DELETE SET NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Bags_Game
                ON Bags (GameId);
            CREATE TABLE IF NOT EXISTS Mods (
                Id TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                Name TEXT NOT NULL,
                Version TEXT NULL,
                ArchivePath TEXT NULL,
                AddedAt TEXT NOT NULL,
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_Mods_Id_Game
                ON Mods (Id, GameId);
            CREATE INDEX IF NOT EXISTS IX_Mods_Game
                ON Mods (GameId);
            CREATE TABLE IF NOT EXISTS ModConnectSources (
                ModId TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                Platform TEXT NOT NULL,
                PlatformGameId TEXT NULL,
                PlatformModId TEXT NULL,
                PackageId TEXT NULL,
                Name TEXT NULL,
                Author TEXT NULL,
                InstalledVersion TEXT NULL,
                ModPageUrl TEXT NULL,
                DownloadedFileId TEXT NULL,
                Description TEXT NULL,
                LastUpdatedAt TEXT NULL,
                LatestChangelog TEXT NULL,
                FilesJson TEXT NOT NULL DEFAULT '[]',
                AvailableVersionsJson TEXT NOT NULL DEFAULT '[]',
                DependenciesJson TEXT NOT NULL DEFAULT '[]',
                RecognitionMethod TEXT NOT NULL,
                Status TEXT NOT NULL,
                EvidenceJson TEXT NOT NULL,
                LastVerifiedAt TEXT NULL,
                FOREIGN KEY (ModId, GameId) REFERENCES Mods (Id, GameId) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_ModConnectSources_Game
                ON ModConnectSources (GameId);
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
            CREATE INDEX IF NOT EXISTS IX_RelayShieldScans_Sha256
                ON RelayShieldScans (Sha256);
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
            CREATE INDEX IF NOT EXISTS IX_DeploymentRegistry_Game
                ON DeploymentRegistry (GameId);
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
            CREATE INDEX IF NOT EXISTS IX_InstallTransactions_GameState
                ON InstallTransactions (GameId, State);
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
            CREATE TABLE IF NOT EXISTS ModFileIndex (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                ModVersion TEXT NULL,
                SourcePath TEXT NOT NULL,
                DestinationPath TEXT NOT NULL,
                FileName TEXT NOT NULL,
                Extension TEXT NOT NULL,
                Size INTEGER NOT NULL,
                Sha256 TEXT NULL,
                Engine TEXT NOT NULL DEFAULT 'Unknown',
                Loader TEXT NOT NULL DEFAULT 'Unknown',
                IsActive INTEGER NOT NULL,
                IndexedAt TEXT NOT NULL,
                PRIMARY KEY (GameId, ModId, DestinationPath),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModConflictCheckResults (
                GameId TEXT NOT NULL PRIMARY KEY,
                Status TEXT NOT NULL,
                ResultJson TEXT NOT NULL,
                CheckedAt TEXT NOT NULL,
                Snapshot TEXT NOT NULL,
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_ModFileIndex_GameDestination
                ON ModFileIndex (GameId, DestinationPath);
            CREATE TABLE IF NOT EXISTS ModConflictEdges (
                Id TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                State TEXT NOT NULL,
                Reason TEXT NOT NULL,
                ProblemPathsJson TEXT NOT NULL,
                Severity TEXT NOT NULL,
                Confidence TEXT NOT NULL,
                Source TEXT NOT NULL,
                EvidenceJson TEXT NOT NULL,
                Scope TEXT NOT NULL,
                Status TEXT NOT NULL,
                VerifiedAt TEXT NOT NULL,
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModConflictMembers (
                EdgeId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                PRIMARY KEY (EdgeId, ModId),
                FOREIGN KEY (EdgeId) REFERENCES ModConflictEdges (Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_ModConflictEdges_Game
                ON ModConflictEdges (GameId);
            CREATE TABLE IF NOT EXISTS ModGodotResourceIndex (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                ResourcePath TEXT NOT NULL,
                ResourceType TEXT NOT NULL,
                Size INTEGER NOT NULL,
                Sha256 TEXT NULL,
                AnalysisStatus TEXT NOT NULL,
                FormatVersion TEXT NULL,
                IndexedAt TEXT NOT NULL,
                PRIMARY KEY (GameId, ModId, ResourcePath),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_ModGodotResourceIndex_GameResource
                ON ModGodotResourceIndex (GameId, ResourcePath);
            CREATE TABLE IF NOT EXISTS ModGodotScriptIndex (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                ScriptPath TEXT NOT NULL,
                FunctionName TEXT NOT NULL,
                InteractionKind TEXT NOT NULL,
                TargetClass TEXT NULL,
                SourcePath TEXT NOT NULL,
                AnalysisStatus TEXT NOT NULL,
                IndexedAt TEXT NOT NULL,
                PRIMARY KEY (GameId, ModId, ScriptPath, FunctionName, InteractionKind),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModUnrealResourceIndex (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                ResourcePath TEXT NOT NULL,
                ResourceType TEXT NOT NULL,
                Size INTEGER NOT NULL,
                Sha256 TEXT NULL,
                PackageKind TEXT NOT NULL,
                FormatVersion TEXT NULL,
                MountPoint TEXT NULL,
                AnalysisStatus TEXT NOT NULL,
                IndexedAt TEXT NOT NULL,
                PRIMARY KEY (GameId, ModId, ResourcePath, SourcePath),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_ModUnrealResourceIndex_GameResource
                ON ModUnrealResourceIndex (GameId, ResourcePath);
            CREATE TABLE IF NOT EXISTS ModUnityAssemblyIndex (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                AssemblyName TEXT NOT NULL,
                AssemblyVersion TEXT NULL,
                PluginId TEXT NULL,
                Sha256 TEXT NULL,
                Runtime TEXT NULL,
                Loader TEXT NULL,
                Architecture TEXT NULL,
                AnalysisStatus TEXT NOT NULL,
                IndexedAt TEXT NOT NULL,
                PRIMARY KEY (GameId, ModId, SourcePath, AssemblyName),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModUnityHarmonyIndex (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                TargetType TEXT NULL,
                TargetMethod TEXT NULL,
                Signature TEXT NULL,
                PatchKind TEXT NOT NULL,
                Priority INTEGER NULL,
                BeforeJson TEXT NOT NULL,
                AfterJson TEXT NOT NULL,
                AnalysisStatus TEXT NOT NULL,
                IndexedAt TEXT NOT NULL,
                PRIMARY KEY (GameId, ModId, SourcePath, TargetType, TargetMethod, PatchKind),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods (Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModUnityAssetIndex (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                AssetPath TEXT NOT NULL,
                AssetType TEXT NOT NULL,
                Size INTEGER NOT NULL,
                Sha256 TEXT NULL,
                AnalysisStatus TEXT NOT NULL,
                IndexedAt TEXT NOT NULL,
                PRIMARY KEY (GameId, ModId, SourcePath, AssetPath),
                FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods (Id) ON DELETE CASCADE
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
            CREATE TABLE IF NOT EXISTS DiagnosticsEvents (
                Id TEXT NOT NULL PRIMARY KEY,
                Signature TEXT NOT NULL UNIQUE,
                GameId TEXT NULL,
                PayloadJson TEXT NOT NULL,
                IsActive INTEGER NOT NULL DEFAULT 1,
                IsRead INTEGER NOT NULL DEFAULT 0,
                FirstSeenAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_DiagnosticsEvents_Active
                ON DiagnosticsEvents (IsActive, UpdatedAt);
            CREATE TABLE IF NOT EXISTS DiagnosticsLogCursors (
                GameId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                ByteOffset INTEGER NOT NULL,
                FileLength INTEGER NOT NULL,
                LastWriteTimeUtcTicks INTEGER NOT NULL,
                PRIMARY KEY (GameId, SourcePath)
            );
            CREATE TABLE IF NOT EXISTS DiagnosticsPerformanceSamples (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                Operation TEXT NOT NULL,
                Stage TEXT NULL,
                GameId TEXT NULL,
                GameName TEXT NULL,
                StartedAt TEXT NOT NULL,
                DurationMilliseconds REAL NOT NULL,
                LockWaitMilliseconds REAL NULL,
                ApiRequestCount INTEGER NULL,
                RepeatedAnalysisCount INTEGER NULL,
                DiskBytesRead INTEGER NULL,
                DiskBytesWritten INTEGER NULL,
                ProcessCpuMilliseconds INTEGER NULL,
                WorkingSetBytes INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS IX_DiagnosticsPerformance_StartedAt
                ON DiagnosticsPerformanceSamples (StartedAt);
            CREATE TABLE IF NOT EXISTS SmartRepairHistory (
                PlanId TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                GameName TEXT NOT NULL,
                ModId TEXT NULL,
                ModName TEXT NULL,
                DiagnosticId TEXT NOT NULL,
                Kind TEXT NOT NULL,
                Status TEXT NOT NULL,
                Completed INTEGER NOT NULL,
                Description TEXT NOT NULL,
                FailureReason TEXT NULL,
                VerifiedPathsJson TEXT NOT NULL,
                RevertedPathsJson TEXT NOT NULL,
                CompletedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_SmartRepairHistory_GameCompleted
                ON SmartRepairHistory (GameId, CompletedAt DESC);
            CREATE TABLE IF NOT EXISTS ModUpdateChecks (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SourceSignature TEXT NOT NULL,
                InstalledVersion TEXT NULL,
                Status TEXT NOT NULL,
                AvailableVersion TEXT NULL,
                AvailableFileId TEXT NULL,
                AvailableAt TEXT NULL,
                Changelog TEXT NULL,
                UpdateUrl TEXT NULL,
                GameCompatibility TEXT NOT NULL,
                LoaderCompatibility TEXT NOT NULL,
                Diagnostic TEXT NULL,
                LastAttemptAt TEXT NOT NULL,
                LastSuccessfulCheckAt TEXT NULL,
                PRIMARY KEY (GameId, ModId),
                FOREIGN KEY (ModId, GameId) REFERENCES Mods (Id, GameId) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS ModUpdateNotifications (
                Id TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SourceSignature TEXT NOT NULL,
                GameName TEXT NOT NULL,
                ModName TEXT NOT NULL,
                Author TEXT NULL,
                Platform TEXT NOT NULL,
                InstalledVersion TEXT NOT NULL,
                AvailableVersion TEXT NOT NULL,
                AvailableFileId TEXT NULL,
                AvailableAt TEXT NULL,
                Changelog TEXT NULL,
                UpdateUrl TEXT NULL,
                Status TEXT NOT NULL,
                GameCompatibility TEXT NOT NULL,
                LoaderCompatibility TEXT NOT NULL,
                Diagnostic TEXT NULL,
                IsActive INTEGER NOT NULL DEFAULT 1,
                IsRead INTEGER NOT NULL DEFAULT 0,
                LastDismissedLaunchCount INTEGER NOT NULL DEFAULT 0,
                FirstSeenAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                FOREIGN KEY (ModId, GameId) REFERENCES Mods (Id, GameId) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_ModUpdateNotifications_Active
                ON ModUpdateNotifications (IsActive, GameId);
            CREATE TABLE IF NOT EXISTS ModUpdateTransactions (
                TransactionId TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                State TEXT NOT NULL,
                TransactionJson TEXT NOT NULL,
                StartedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_ModUpdateTransactions_State
                ON ModUpdateTransactions (State, StartedAt);
            CREATE TRIGGER IF NOT EXISTS InvalidateModUpdateCheckOnModChange
            AFTER UPDATE OF GameId, Version, IdentityJson ON Mods
            WHEN OLD.GameId IS NOT NEW.GameId
              OR OLD.Version IS NOT NEW.Version
              OR OLD.IdentityJson IS NOT NEW.IdentityJson
            BEGIN
                UPDATE ModUpdateChecks
                SET SourceSignature = '',
                    InstalledVersion = NEW.Version,
                    Status = 'Unknown',
                    AvailableVersion = NULL,
                    AvailableFileId = NULL,
                    AvailableAt = NULL,
                    Changelog = NULL,
                    UpdateUrl = NULL,
                    Diagnostic = 'Zmieniono wersję lub tożsamość moda; wymagane jest ponowne sprawdzenie.',
                    LastSuccessfulCheckAt = NULL
                WHERE ModId = NEW.Id AND GameId = NEW.GameId;
                UPDATE ModUpdateNotifications
                SET IsActive = 0,
                    UpdatedAt = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
                WHERE ModId = NEW.Id;
            END;
            CREATE TRIGGER IF NOT EXISTS InvalidateModUpdateCheckOnSourceInsert
            AFTER INSERT ON ModConnectSources
            BEGIN
                UPDATE ModUpdateChecks
                SET SourceSignature = '',
                    Status = 'Unknown',
                    AvailableVersion = NULL,
                    AvailableFileId = NULL,
                    AvailableAt = NULL,
                    Changelog = NULL,
                    UpdateUrl = NULL,
                    Diagnostic = 'Zmieniono źródło moda; wymagane jest ponowne sprawdzenie.',
                    LastSuccessfulCheckAt = NULL
                WHERE ModId = NEW.ModId AND GameId = NEW.GameId;
                UPDATE ModUpdateNotifications
                SET IsActive = 0,
                    UpdatedAt = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
                WHERE ModId = NEW.ModId;
            END;
            CREATE TRIGGER IF NOT EXISTS InvalidateModUpdateCheckOnSourceChange
            AFTER UPDATE OF GameId, Platform, PlatformGameId, PlatformModId, PackageId,
                InstalledVersion, ModPageUrl, DownloadedFileId, Status ON ModConnectSources
            WHEN OLD.GameId IS NOT NEW.GameId
              OR OLD.Platform IS NOT NEW.Platform
              OR OLD.PlatformGameId IS NOT NEW.PlatformGameId
              OR OLD.PlatformModId IS NOT NEW.PlatformModId
              OR OLD.PackageId IS NOT NEW.PackageId
              OR OLD.InstalledVersion IS NOT NEW.InstalledVersion
              OR OLD.ModPageUrl IS NOT NEW.ModPageUrl
              OR OLD.DownloadedFileId IS NOT NEW.DownloadedFileId
              OR OLD.Status IS NOT NEW.Status
            BEGIN
                UPDATE ModUpdateChecks
                SET SourceSignature = '',
                    Status = 'Unknown',
                    AvailableVersion = NULL,
                    AvailableFileId = NULL,
                    AvailableAt = NULL,
                    Changelog = NULL,
                    UpdateUrl = NULL,
                    Diagnostic = 'Zmieniono źródło moda; wymagane jest ponowne sprawdzenie.',
                    LastSuccessfulCheckAt = NULL
                WHERE ModId = NEW.ModId AND GameId = NEW.GameId;
                UPDATE ModUpdateNotifications
                SET IsActive = 0,
                    UpdatedAt = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
                WHERE ModId = NEW.ModId;
            END;
            CREATE TRIGGER IF NOT EXISTS InvalidateModUpdateCheckOnSourceDelete
            AFTER DELETE ON ModConnectSources
            BEGIN
                UPDATE ModUpdateChecks
                SET SourceSignature = '',
                    Status = 'Unknown',
                    AvailableVersion = NULL,
                    AvailableFileId = NULL,
                    AvailableAt = NULL,
                    Changelog = NULL,
                    UpdateUrl = NULL,
                    Diagnostic = 'Usunięto źródło moda; wymagane jest ponowne sprawdzenie.',
                    LastSuccessfulCheckAt = NULL
                WHERE ModId = OLD.ModId AND GameId = OLD.GameId;
                UPDATE ModUpdateNotifications
                SET IsActive = 0,
                    UpdatedAt = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
                WHERE ModId = OLD.ModId;
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        await using (var transaction = connection.BeginTransaction())
        {
            await using var cleanup = connection.CreateCommand();
            cleanup.Transaction = transaction;
            cleanup.CommandText = """
                UPDATE DependencyNotifications
                SET PayloadJson = json_set(PayloadJson, '$.isSearchingDependencies', json('false'))
                WHERE json_extract(PayloadJson, '$.isSearchingDependencies') = 1;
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
            ("Description", "TEXT NULL"),
            ("LastUpdatedAt", "TEXT NULL"),
            ("LatestChangelog", "TEXT NULL"),
            ("FilesJson", "TEXT NOT NULL DEFAULT '[]'"),
            ("AvailableVersionsJson", "TEXT NOT NULL DEFAULT '[]'"),
            ("DependenciesJson", "TEXT NOT NULL DEFAULT '[]'")
        })
        {
            await AddColumnIfMissingAsync(connection, "ModConnectSources", column,
                $"ALTER TABLE ModConnectSources ADD COLUMN {column} {definition};", cancellationToken);
        }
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
        await AddColumnIfMissingAsync(connection, "ModUpdateNotifications", "Author",
            "ALTER TABLE ModUpdateNotifications ADD COLUMN Author TEXT NULL;", cancellationToken);
        await AddColumnIfMissingAsync(connection, "ModUpdateNotifications", "LastDismissedLaunchCount",
            "ALTER TABLE ModUpdateNotifications ADD COLUMN LastDismissedLaunchCount INTEGER NOT NULL DEFAULT 0;",
            cancellationToken);

        await SqliteModDependencyGraphStore.BackfillMissingSourcesAsync(connection, cancellationToken);
        await SqliteConnectSourceStore.BackfillMissingAsync(connection, cancellationToken);
        await InitializeShieldDatabaseAsync(paths, cancellationToken);
        await SetDatabaseVersionAsync(connection, CurrentDatabaseVersion, cancellationToken);
    }

    private static async Task InitializeShieldDatabaseAsync(
        AppDataPaths paths,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.ShieldDirectory);
        var existingDatabase = File.Exists(paths.ShieldDatabasePath)
            && new FileInfo(paths.ShieldDatabasePath).Length > 0;

        var shieldBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = paths.ShieldDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        await using var shieldConnection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(shieldBuilder);
        await shieldConnection.OpenAsync(cancellationToken);
        await BackupBeforeMigrationAsync(
            shieldConnection,
            paths.ShieldDatabasePath,
            paths.BackupsDirectory,
            "shield",
            CurrentShieldDatabaseVersion,
            existingDatabase,
            cancellationToken);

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
        await SetDatabaseVersionAsync(
            shieldConnection,
            CurrentShieldDatabaseVersion,
            cancellationToken);
    }

    private static async Task BackupBeforeMigrationAsync(
        SqliteConnection source,
        string sourcePath,
        string backupsDirectory,
        string databaseName,
        int currentVersion,
        bool databaseExisted,
        CancellationToken cancellationToken)
    {
        var version = await GetDatabaseVersionAsync(source, cancellationToken);
        if (version > currentVersion)
            throw new InvalidDataException(
                $"The {databaseName} database schema version {version} is newer than supported version {currentVersion}.");
        if (!databaseExisted || version == currentVersion)
            return;

        var databaseBackupDirectory = Path.Combine(backupsDirectory, "Database");
        Directory.CreateDirectory(databaseBackupDirectory);
        var backupPath = Path.Combine(
            databaseBackupDirectory,
            $"{databaseName}-pre-migration-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.db");
        var backupConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        await using var backup = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(backupConnectionString);
        await backup.OpenAsync(cancellationToken);
        source.BackupDatabase(backup);

        await using var integrityCommand = backup.CreateCommand();
        integrityCommand.CommandText = "PRAGMA integrity_check;";
        var integrity = Convert.ToString(
            await integrityCommand.ExecuteScalarAsync(cancellationToken));
        if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"The {databaseName} database backup failed its integrity check.");
    }

    private static async Task<int> GetDatabaseVersionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task SetDatabaseVersionAsync(
        SqliteConnection connection,
        int version,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA user_version = {version};";
        await command.ExecuteNonQueryAsync(cancellationToken);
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

        await using var relayConnection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(relayBuilder);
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
