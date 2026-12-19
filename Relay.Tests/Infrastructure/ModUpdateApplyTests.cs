using System.Reflection;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Connect;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;
using Xunit.Sdk;

namespace Relay.Tests.Infrastructure;

[XunitTestCaseDiscoverer("Xunit.Sdk.FactDiscoverer", "xunit.execution.dotnet")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class IsolatedMemoryAuditFactAttribute : FactAttribute
{
    public IsolatedMemoryAuditFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RELAY_MEMORY_AUDIT_RESULTS")))
            Skip = "Set RELAY_MEMORY_AUDIT_RESULTS to run the isolated 12-minute audit.";
    }
}

public sealed class ModUpdateApplyTests
{
    [IsolatedMemoryAuditFact]
    public async Task IsolatedReleaseMemoryStabilityAudit()
    {
        var resultsPath = Environment.GetEnvironmentVariable("RELAY_MEMORY_AUDIT_RESULTS");
        var resultPath = resultsPath!;
        var auditDirectory = Path.GetDirectoryName(resultPath)!;
        var testRoot = Path.Combine(auditDirectory, "isolated-run-" + Guid.NewGuid().ToString("N"));
        var startedAtUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        Directory.CreateDirectory(testRoot);

        var paths = new AppDataPaths(Path.Combine(testRoot, "app-data"));
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        var gameDirectory = Path.Combine(testRoot, "synthetic-game");
        Directory.CreateDirectory(gameDirectory);
        await File.WriteAllBytesAsync(
            Path.Combine(gameDirectory, "game.pck"),
            "synthetic inert fixture"u8.ToArray());
        var game = new Game
        {
            Name = "Synthetic memory stability fixture",
            InstallPath = gameDirectory,
            EngineName = "Godot",
            EngineStatus = "GE"
        };
        await new SqliteGameRepository(paths).UpsertAsync(game);

        await using (var seedConnection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
        {
            await seedConnection.OpenAsync();
            await using var transaction = await seedConnection.BeginTransactionAsync();
            for (var index = 0; index < 1000; index++)
            {
                await using var command = seedConnection.CreateCommand();
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = """
                    INSERT INTO Mods (
                        Id, GameId, Name, AddedAt,
                        ArchiveSize, Format, ModType, Status,
                        CopiedFilesJson, BackupFilesJson, DeploymentFilesJson, DeploymentMethod)
                    VALUES ($id, $gameId, $name, $addedAt, 0, 'ZIP', 'Nierozpoznany', 'NIEZAINSTALOWANY',
                            '[]', '[]', '[]', 'Nieznana');
                    """;
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                command.Parameters.AddWithValue("$name", $"Synthetic mod {index:D4}");
                command.Parameters.AddWithValue("$addedAt", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }

        var app = IsolatedDesktopRelayProcess.Start(GetRelayAppExecutable(), paths.RootDirectory, testRoot);
        var samples = new List<object>();
        var normalShutdown = false;
        var processId = app.ProcessId;
        try
        {
            var windowDeadline = DateTimeOffset.UtcNow.AddSeconds(60);
            while (app.OwnedWindowCountOnTestDesktop == 0
                   && DateTimeOffset.UtcNow < windowDeadline)
            {
                Assert.True(app.IsRunning, "Relay exited before creating its isolated window.");
                await Task.Delay(250);
            }
            Assert.True(app.OwnedWindowCountOnTestDesktop > 0,
                "Relay did not create a window on its isolated desktop.");
            Assert.Equal(0, app.OwnedWindowCountOnCurrentDesktop);

            var readOnlyConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = paths.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private
            }.ToString();
            await using (var monitorConnection = new SqliteConnection(readOnlyConnectionString))
            {
                await monitorConnection.OpenAsync();
                var startupDeadline = DateTimeOffset.UtcNow.AddSeconds(60);
                while (DateTimeOffset.UtcNow < startupDeadline
                       && await ReadStartupSampleCountAsync(monitorConnection) == 0)
                {
                    Assert.True(app.IsRunning, "Relay exited before startup completed.");
                    await Task.Delay(500);
                }
                Assert.True(await ReadStartupSampleCountAsync(monitorConnection) > 0,
                    "Relay startup did not complete in the isolated process.");
                Assert.Equal(1000L, await ReadScalarAsync(
                    monitorConnection,
                    "SELECT COUNT(*) FROM Mods WHERE GameId = $gameId;",
                    ("$gameId", game.Id.ToString("D"))));

                await Task.Delay(TimeSpan.FromSeconds(30));
                samples.Add(await CaptureMemorySampleAsync(app, monitorConnection, paths.DatabasePath));
                for (var minute = 1; minute <= 12; minute++)
                {
                    await Task.Delay(TimeSpan.FromMinutes(1));
                    Assert.True(app.IsRunning, $"Relay exited during minute {minute}.");
                    Assert.Equal(0, app.OwnedWindowCountOnCurrentDesktop);
                    samples.Add(await CaptureMemorySampleAsync(app, monitorConnection, paths.DatabasePath));
                }
            }

            app.RequestGracefulClose();
            var shutdownDeadline = DateTimeOffset.UtcNow.AddSeconds(45);
            while (app.IsRunning && DateTimeOffset.UtcNow < shutdownDeadline)
                await Task.Delay(250);
            Assert.False(app.IsRunning, "Relay did not exit after WM_CLOSE.");
            normalShutdown = true;

            SqliteConnection.ClearAllPools();
            await using var verificationConnection = new SqliteConnection(readOnlyConnectionString);
            await verificationConnection.OpenAsync();
            Assert.Equal(1000L, await ReadScalarAsync(
                verificationConnection,
                "SELECT COUNT(*) FROM Mods WHERE GameId = $gameId;",
                ("$gameId", game.Id.ToString("D"))));
            Assert.Equal("ok", await ReadTextAsync(verificationConnection, "PRAGMA integrity_check;"));
            Assert.Equal(0L, await ReadScalarAsync(
                verificationConnection,
                "SELECT COUNT(*) FROM pragma_foreign_key_check;"));

            var result = new
            {
                ProcessId = processId,
                StartedAtUtc = startedAtUtc,
                Elapsed = stopwatch.Elapsed,
                NormalShutdown = normalShutdown,
                SyntheticModCount = 1000,
                Samples = samples
            };
            await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(result));

            static async Task<long> ReadStartupSampleCountAsync(SqliteConnection connection) =>
                await ReadScalarAsync(
                    connection,
                    """
                    SELECT COUNT(*)
                    FROM DiagnosticsPerformanceSamples
                    WHERE Operation = 'RelayStartup'
                      AND Stage = 'DatabaseAndViewModelInitialization';
                    """);

            static async Task<long> ReadScalarAsync(
                SqliteConnection connection,
                string sql,
                params (string Name, object Value)[] parameters)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                foreach (var parameter in parameters)
                    command.Parameters.AddWithValue(parameter.Name, parameter.Value);
                return Convert.ToInt64(await command.ExecuteScalarAsync());
            }

            static async Task<string> ReadTextAsync(SqliteConnection connection, string sql)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                return Convert.ToString(await command.ExecuteScalarAsync())!;
            }

            static async Task<object> CaptureMemorySampleAsync(
                IsolatedDesktopRelayProcess isolatedApp,
                SqliteConnection connection,
                string databasePath)
            {
                using var process = Process.GetProcessById(isolatedApp.ProcessId);
                process.Refresh();
                var dataVersion = await ReadScalarAsync(connection, "PRAGMA data_version;");
                var database = new FileInfo(databasePath);
                var walPath = databasePath + "-wal";
                var wal = new FileInfo(walPath);
                return new
                {
                    CapturedAtUtc = DateTimeOffset.UtcNow,
                    PrivateBytes = process.PrivateMemorySize64,
                    WorkingSetBytes = process.WorkingSet64,
                    Handles = process.HandleCount,
                    Threads = process.Threads.Count,
                    DatabaseDataVersion = dataVersion,
                    DatabaseBytes = database.Exists ? database.Length : 0,
                    DatabaseLastWriteUtc = database.Exists ? database.LastWriteTimeUtc : DateTime.MinValue,
                    WalBytes = wal.Exists ? wal.Length : 0,
                    WalLastWriteUtc = wal.Exists ? wal.LastWriteTimeUtc : DateTime.MinValue
                };
            }
        }
        finally
        {
            app.Dispose();
        }
    }

    [Fact]
    public async Task NormalAppStartupRollsBackInterruptedInstallOnSyntheticData()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayAppStartupInstallRecovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Path.Combine(root, "synthetic-game");
            Directory.CreateDirectory(gameDirectory);
            var independentPath = Path.Combine(gameDirectory, "independent.cfg");
            await File.WriteAllTextAsync(independentPath, "independent original content");
            var game = new Game
            {
                Name = "Synthetic interrupted-install game",
                InstallPath = gameDirectory
            };
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);

            var archivePath = Path.Combine(root, "synthetic-mod.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                await using var entry = archive.CreateEntry("inert.txt").Open();
                await entry.WriteAsync("synthetic inert payload"u8.ToArray());
            }
            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                Name = "Synthetic interrupted-install mod",
                ArchivePath = archivePath,
                ArchiveSize = new FileInfo(archivePath).Length,
                Format = "ZIP",
                ModType = "Nierozpoznany",
                DeploymentFilesJson = "[]",
                Status = "NIEZAINSTALOWANY"
            };
            var mods = new SqliteModRepository(paths);
            await mods.UpsertAsync(mod);

            var transactionId = Guid.NewGuid();
            var destinationPath = Path.Combine(gameDirectory, "Content", "synthetic-mod.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            var sourcePath = Path.Combine(root, "staged-mod.bin");
            const string deployedContent = "partial synthetic deployment";
            const string originalContent = "verified synthetic preimage";
            await File.WriteAllTextAsync(sourcePath, deployedContent);
            await File.WriteAllTextAsync(destinationPath, deployedContent);
            var backupPath = Path.Combine(paths.BackupsDirectory, game.Id.ToString("D"), "install-preimage.bin");
            var deployedHash = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(deployedContent)))
                .ToLowerInvariant();
            var originalBytes = Encoding.UTF8.GetBytes(originalContent);
            var originalHash = Convert.ToHexString(SHA256.HashData(originalBytes)).ToLowerInvariant();
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            await File.WriteAllBytesAsync(backupPath, originalBytes);

            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using (var journal = connection.CreateCommand())
                {
                    journal.Transaction = (SqliteTransaction)transaction;
                    journal.CommandText = """
                        INSERT INTO InstallTransactions
                            (TransactionId, GameId, GameName, ModId, ModName, InstallPath,
                             PreviousRegistryJson, State, StartedAt, UpdatedAt)
                        VALUES
                            ($transactionId, $gameId, $gameName, $modId, $modName, $installPath,
                             '[]', 'INSTALLING', $now, $now);
                        """;
                    journal.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
                    journal.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                    journal.Parameters.AddWithValue("$gameName", game.Name);
                    journal.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
                    journal.Parameters.AddWithValue("$modName", mod.Name);
                    journal.Parameters.AddWithValue("$installPath", Path.GetFullPath(game.InstallPath));
                    journal.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                    await journal.ExecuteNonQueryAsync();
                }

                await using (var fileJournal = connection.CreateCommand())
                {
                    fileJournal.Transaction = (SqliteTransaction)transaction;
                    fileJournal.CommandText = """
                        INSERT INTO InstallTransactionFiles
                            (Id, TransactionId, Sequence, SourcePath, DestinationPath, SourceSha256,
                             OriginalExisted, OriginalBackupPath, OriginalBackupSha256, OriginalBackupSize,
                             StagingPath, CreatedDirectoriesJson, State, Method)
                        VALUES
                            ($id, $transactionId, 0, $sourcePath, $destinationPath, $deployedHash,
                             1, $backupPath, $originalHash, $originalSize,
                             $stagingPath, '[]', 'DEPLOYED', 'COPY');
                        """;
                    fileJournal.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                    fileJournal.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
                    fileJournal.Parameters.AddWithValue("$sourcePath", Path.GetFullPath(sourcePath));
                    fileJournal.Parameters.AddWithValue("$destinationPath", Path.GetFullPath(destinationPath));
                    fileJournal.Parameters.AddWithValue("$deployedHash", deployedHash);
                    fileJournal.Parameters.AddWithValue("$backupPath", Path.GetFullPath(backupPath));
                    fileJournal.Parameters.AddWithValue("$originalHash", originalHash);
                    fileJournal.Parameters.AddWithValue("$originalSize", originalBytes.LongLength);
                    fileJournal.Parameters.AddWithValue(
                        "$stagingPath",
                        Path.Combine(Path.GetDirectoryName(destinationPath)!, ".relay-install-synthetic.tmp"));
                    await fileJournal.ExecuteNonQueryAsync();
                }

                await using (var deployment = connection.CreateCommand())
                {
                    deployment.Transaction = (SqliteTransaction)transaction;
                    deployment.CommandText = """
                        INSERT INTO DeploymentRegistry
                            (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
                        VALUES
                            ($gameId, $modId, $fileName, $sourcePath, $destinationPath, 'COPY',
                             $hash, $size, $deployedAt);
                        """;
                    deployment.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                    deployment.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
                    deployment.Parameters.AddWithValue("$fileName", Path.GetFileName(destinationPath));
                    deployment.Parameters.AddWithValue("$sourcePath", Path.GetFullPath(sourcePath));
                    deployment.Parameters.AddWithValue("$destinationPath", Path.GetFullPath(destinationPath));
                    deployment.Parameters.AddWithValue("$hash", deployedHash);
                    deployment.Parameters.AddWithValue("$size", Encoding.UTF8.GetByteCount(deployedContent));
                    deployment.Parameters.AddWithValue("$deployedAt", DateTimeOffset.UtcNow.ToString("O"));
                    await deployment.ExecuteNonQueryAsync();
                }

                await transaction.CommitAsync();
            }

            var appPath = GetRelayAppExecutable();
            var startupSamplesBefore = await GetRelayStartupSampleCountAsync(paths);
            var app = IsolatedDesktopRelayProcess.Start(appPath, paths.RootDirectory, root);
            try
            {
                var deadline = Stopwatch.StartNew();
                string? transactionState = null;
                while (deadline.Elapsed < TimeSpan.FromSeconds(60))
                {
                    Assert.True(app.IsRunning, "Relay exited before ordinary startup recovery completed.");
                    transactionState = await ReadInstallTransactionStateAsync(paths, transactionId);
                    if (transactionState == "ROLLED_BACK"
                        && await GetRelayStartupSampleCountAsync(paths) > startupSamplesBefore
                        && app.OwnedWindowCountOnTestDesktop > 0)
                    {
                        break;
                    }
                    await Task.Delay(250);
                }

                Assert.Equal("ROLLED_BACK", transactionState);
                Assert.True(await GetRelayStartupSampleCountAsync(paths) > startupSamplesBefore);
                Assert.True(app.OwnedWindowCountOnTestDesktop > 0);
                Assert.Equal(0, app.OwnedWindowCountOnCurrentDesktop);

                app.RequestGracefulClose();
                var shutdownDeadline = DateTimeOffset.UtcNow.AddSeconds(45);
                while (app.IsRunning && DateTimeOffset.UtcNow < shutdownDeadline)
                    await Task.Delay(250);
                Assert.False(app.IsRunning, "Relay did not exit after a normal close request.");
            }
            finally
            {
                app.Dispose();
            }

            SqliteConnection.ClearAllPools();
            Assert.Equal(originalContent, await File.ReadAllTextAsync(destinationPath));
            Assert.Equal("independent original content", await File.ReadAllTextAsync(independentPath));
            var persistedMod = Assert.Single(await mods.GetByGameAsync(game.Id));
            Assert.Equal("NIEZAINSTALOWANY", persistedMod.Status);
            Assert.Equal("[]", persistedMod.DeploymentFilesJson);
            await using var verification = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = paths.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
            await verification.OpenAsync();
            await using var registry = verification.CreateCommand();
            registry.CommandText = """
                SELECT COUNT(*) FROM DeploymentRegistry
                WHERE GameId = $gameId AND ModId = $modId;
                """;
            registry.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
            registry.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
            Assert.Equal(0L, (long)(await registry.ExecuteScalarAsync())!);
            await using var integrity = verification.CreateCommand();
            integrity.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", (string)(await integrity.ExecuteScalarAsync())!);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NormalStartupKeepsInterruptedInstallUntouchedWhileSafeScanRecoveryIsPending()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "RelayAppStartupSafeScanInstallGate",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var localAppDataRelayRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Relay");
            Assert.True(
                Directory.Exists(localAppDataRelayRoot),
                "BLOCKED: app startup would create a directory outside the isolated synthetic data root.");

            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Path.Combine(root, "synthetic-game");
            Directory.CreateDirectory(gameDirectory);
            var game = new Game
            {
                Name = "Synthetic Safe Scan and install recovery game",
                InstallPath = gameDirectory,
                EngineStatus = "UN"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);

            const string activeContent = "unchanged active deployment";
            const string partialInstallContent = "unchanged partial install";
            const string originalPreimage = "verified pre-install content";
            var activeDestination = Path.Combine(gameDirectory, "Content", "active-mod.bin");
            var partialDestination = Path.Combine(gameDirectory, "Content", "pending-mod.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(activeDestination)!);
            await File.WriteAllTextAsync(activeDestination, activeContent);
            await File.WriteAllTextAsync(partialDestination, partialInstallContent);

            var activeSource = Path.Combine(root, "active-source.bin");
            var partialSource = Path.Combine(root, "partial-source.bin");
            await File.WriteAllTextAsync(activeSource, activeContent);
            await File.WriteAllTextAsync(partialSource, partialInstallContent);
            var activeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(activeContent)))
                .ToLowerInvariant();
            var partialHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(partialInstallContent)))
                .ToLowerInvariant();
            var preimageBytes = Encoding.UTF8.GetBytes(originalPreimage);
            var preimageHash = Convert.ToHexString(SHA256.HashData(preimageBytes)).ToLowerInvariant();
            var backupPath = Path.Combine(
                paths.BackupsDirectory,
                game.Id.ToString("D"),
                "pending-install-preimage.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            await File.WriteAllBytesAsync(backupPath, preimageBytes);

            var activeModId = Guid.NewGuid();
            var activeDeployment = new ModDeploymentFile
            {
                GameId = game.Id,
                ModId = activeModId,
                FileName = Path.GetFileName(activeDestination),
                SourcePath = Path.GetFullPath(activeSource),
                DestinationPath = Path.GetFullPath(activeDestination),
                Method = "COPY",
                Sha256 = activeHash,
                Size = Encoding.UTF8.GetByteCount(activeContent)
            };
            var activeMod = new Mod
            {
                Id = activeModId,
                GameId = game.Id,
                Name = "Synthetic active mod",
                Status = "AKTYWNY",
                DeploymentFilesJson = JsonSerializer.Serialize(new[] { activeDeployment })
            };
            var pendingMod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                Name = "Synthetic interrupted install",
                Status = "NIEZAINSTALOWANY",
                DeploymentFilesJson = "[]"
            };
            var mods = new SqliteModRepository(paths);
            await mods.UpsertAsync(activeMod);
            await mods.UpsertAsync(pendingMod);

            var transactionId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow.ToString("O");
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using (var registry = connection.CreateCommand())
                {
                    registry.Transaction = (SqliteTransaction)transaction;
                    registry.CommandText = """
                        INSERT INTO DeploymentRegistry
                            (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
                        VALUES
                            ($gameId, $modId, $fileName, $sourcePath, $destinationPath, 'COPY',
                             $hash, $size, $deployedAt);
                        """;
                    registry.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                    registry.Parameters.AddWithValue("$modId", activeMod.Id.ToString("D"));
                    registry.Parameters.AddWithValue("$fileName", Path.GetFileName(activeDestination));
                    registry.Parameters.AddWithValue("$sourcePath", Path.GetFullPath(activeSource));
                    registry.Parameters.AddWithValue("$destinationPath", Path.GetFullPath(activeDestination));
                    registry.Parameters.AddWithValue("$hash", activeHash);
                    registry.Parameters.AddWithValue("$size", Encoding.UTF8.GetByteCount(activeContent));
                    registry.Parameters.AddWithValue("$deployedAt", now);
                    await registry.ExecuteNonQueryAsync();
                }

                await using (var journal = connection.CreateCommand())
                {
                    journal.Transaction = (SqliteTransaction)transaction;
                    journal.CommandText = """
                        INSERT INTO InstallTransactions
                            (TransactionId, GameId, GameName, ModId, ModName, InstallPath,
                             PreviousRegistryJson, State, StartedAt, UpdatedAt)
                        VALUES
                            ($transactionId, $gameId, $gameName, $modId, $modName, $installPath,
                             $previousRegistry, 'INSTALLING', $now, $now);
                        """;
                    journal.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
                    journal.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                    journal.Parameters.AddWithValue("$gameName", game.Name);
                    journal.Parameters.AddWithValue("$modId", pendingMod.Id.ToString("D"));
                    journal.Parameters.AddWithValue("$modName", pendingMod.Name);
                    journal.Parameters.AddWithValue("$installPath", Path.GetFullPath(gameDirectory));
                    journal.Parameters.AddWithValue(
                        "$previousRegistry",
                        JsonSerializer.Serialize(new[] { activeDeployment }));
                    journal.Parameters.AddWithValue("$now", now);
                    await journal.ExecuteNonQueryAsync();
                }

                await using (var fileJournal = connection.CreateCommand())
                {
                    fileJournal.Transaction = (SqliteTransaction)transaction;
                    fileJournal.CommandText = """
                        INSERT INTO InstallTransactionFiles
                            (Id, TransactionId, Sequence, SourcePath, DestinationPath, SourceSha256,
                             OriginalExisted, OriginalBackupPath, OriginalBackupSha256, OriginalBackupSize,
                             StagingPath, CreatedDirectoriesJson, State, Method)
                        VALUES
                            ($id, $transactionId, 0, $sourcePath, $destinationPath, $sourceHash,
                             1, $backupPath, $backupHash, $backupSize, $stagingPath, '[]', 'DEPLOYED', 'COPY');
                        """;
                    fileJournal.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                    fileJournal.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
                    fileJournal.Parameters.AddWithValue("$sourcePath", Path.GetFullPath(partialSource));
                    fileJournal.Parameters.AddWithValue("$destinationPath", Path.GetFullPath(partialDestination));
                    fileJournal.Parameters.AddWithValue("$sourceHash", partialHash);
                    fileJournal.Parameters.AddWithValue("$backupPath", Path.GetFullPath(backupPath));
                    fileJournal.Parameters.AddWithValue("$backupHash", preimageHash);
                    fileJournal.Parameters.AddWithValue("$backupSize", preimageBytes.LongLength);
                    fileJournal.Parameters.AddWithValue(
                        "$stagingPath",
                        Path.Combine(Path.GetDirectoryName(partialDestination)!, ".relay-install-pending.tmp"));
                    await fileJournal.ExecuteNonQueryAsync();
                }
                await transaction.CommitAsync();
            }

            await using (var shieldConnection = new SqliteConnection(
                             $"Data Source={paths.ShieldDatabasePath};Mode=ReadWriteCreate"))
            {
                await shieldConnection.OpenAsync();
                await using var session = shieldConnection.CreateCommand();
                session.CommandText = """
                    CREATE TABLE IF NOT EXISTS SafeScanSessions (
                        Id TEXT NOT NULL PRIMARY KEY,
                        GameId TEXT NOT NULL,
                        GameInstallPath TEXT NOT NULL,
                        ActiveModIdsJson TEXT NOT NULL,
                        CleanModIdsJson TEXT NOT NULL,
                        BlockedModIdsJson TEXT NOT NULL,
                        State TEXT NOT NULL,
                        UpdatedAt TEXT NOT NULL
                    );
                    INSERT INTO SafeScanSessions
                        (Id, GameId, GameInstallPath, ActiveModIdsJson, CleanModIdsJson,
                         BlockedModIdsJson, State, UpdatedAt)
                    VALUES
                        ($id, $gameId, $installPath, $activeIds, '[]', $blockedIds,
                         'RECOVERY_REQUIRED', $now);
                    """;
                session.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                session.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                session.Parameters.AddWithValue("$installPath", Path.GetFullPath(gameDirectory));
                session.Parameters.AddWithValue("$activeIds", JsonSerializer.Serialize(new[] { activeMod.Id }));
                session.Parameters.AddWithValue("$blockedIds", JsonSerializer.Serialize(new[] { activeMod.Id }));
                session.Parameters.AddWithValue("$now", now);
                await session.ExecuteNonQueryAsync();
            }

            var appPath = GetRelayAppExecutable();
            var safeScanState = "RECOVERY_REQUIRED";
            for (var restart = 0; restart < 2; restart++)
            {
                var startupSamplesBefore = await GetRelayStartupSampleCountAsync(paths);
                var app = IsolatedDesktopRelayProcess.Start(appPath, paths.RootDirectory, root);
                try
                {
                    var deadline = Stopwatch.StartNew();
                    while (deadline.Elapsed < TimeSpan.FromSeconds(60)
                           && await GetRelayStartupSampleCountAsync(paths) <= startupSamplesBefore)
                    {
                        Assert.True(app.IsRunning, "Relay exited before startup recovery completed.");
                        await Task.Delay(250);
                    }

                    Assert.True(await GetRelayStartupSampleCountAsync(paths) > startupSamplesBefore);
                    Assert.True(app.IsRunning);
                    Assert.True(app.OwnedWindowCountOnTestDesktop > 0);
                    Assert.Equal(0, app.OwnedWindowCountOnCurrentDesktop);
                    Assert.Equal("INSTALLING", await ReadInstallTransactionStateAsync(paths, transactionId));
                    safeScanState = await ReadSafeScanSessionStateAsync(paths, game.Id);
                    Assert.Equal("RECOVERY_REQUIRED", safeScanState);
                    Assert.Equal(activeContent, await File.ReadAllTextAsync(activeDestination));
                    Assert.Equal(partialInstallContent, await File.ReadAllTextAsync(partialDestination));
                    Assert.Equal(originalPreimage, await File.ReadAllTextAsync(backupPath));
                    var currentMods = await mods.GetByGameAsync(game.Id);
                    Assert.Equal("AKTYWNY", currentMods.Single(mod => mod.Id == activeMod.Id).Status);
                    Assert.Equal("NIEZAINSTALOWANY", currentMods.Single(mod => mod.Id == pendingMod.Id).Status);

                    app.RequestGracefulClose();
                    var shutdownDeadline = DateTimeOffset.UtcNow.AddSeconds(45);
                    while (app.IsRunning && DateTimeOffset.UtcNow < shutdownDeadline)
                        await Task.Delay(250);
                    Assert.False(app.IsRunning, "Relay did not exit after a normal close request.");
                }
                finally
                {
                    app.Dispose();
                }
                SqliteConnection.ClearAllPools();

                await using var registryConnection = new SqliteConnection(
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = paths.DatabasePath,
                        Mode = SqliteOpenMode.ReadOnly,
                        Cache = SqliteCacheMode.Private
                    }.ToString());
                await registryConnection.OpenAsync();
                await using var registryCheck = registryConnection.CreateCommand();
                registryCheck.CommandText = """
                    SELECT COUNT(*) FROM DeploymentRegistry
                    WHERE GameId = $gameId AND ModId = $modId AND Sha256 = $sha256;
                    """;
                registryCheck.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                registryCheck.Parameters.AddWithValue("$modId", activeMod.Id.ToString("D"));
                registryCheck.Parameters.AddWithValue("$sha256", activeHash);
                Assert.Equal(1L, (long)(await registryCheck.ExecuteScalarAsync())!);
            }

            Assert.Equal("RECOVERY_REQUIRED", safeScanState);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RestartedRecoveryRestoresPartiallyWithdrawnPckAndPreservesBagAndUnrelatedFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayPositiveUpdateRecovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Path.Combine(root, "game");
            Directory.CreateDirectory(Path.Combine(gameDirectory, "mods-unpacked"));
            var independentPath = Path.Combine(gameDirectory, "game.pck");
            await File.WriteAllBytesAsync(independentPath, "independent original game content"u8.ToArray());
            var game = new Game
            {
                Name = "Synthetic Godot recovery game",
                InstallPath = gameDirectory,
                EngineName = "Godot",
                EngineStatus = "GE"
            };
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var mods = new SqliteModRepository(paths);
            var operations = new GameOperationState();
            var warehouse = new ModWarehouseService(paths);
            var library = new ModLibraryService(
                paths,
                warehouse: warehouse,
                gameRepository: games,
                gameOperations: operations,
                modRepository: mods);

            var originalArchive = Path.Combine(root, "source-old.pck");
            var originalBytes = await WriteSyntheticGodotZipAsync(originalArchive, "synthetic previous PCK payload");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Synthetic recovery mod",
                Version = "1.0",
                Format = "PCK",
                ModType = "Pakiet Godot PCK",
                Status = "NIEZAINSTALOWANY",
                ArchiveSize = originalBytes.Length
            };
            var storedOldArchive = await warehouse.StoreArchiveAsync(game, mod, originalArchive);
            var oldMod = mod with { ArchivePath = storedOldArchive };
            await mods.UpsertAsync(oldMod);
            var firstInstall = await library.InstallAsync(oldMod, gameDirectory);
            Assert.Equal("AKTYWNY", firstInstall.Status);
            oldMod = oldMod with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = JsonSerializer.Serialize(firstInstall.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(firstInstall.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(firstInstall.DeploymentFiles),
                DeploymentMethod = firstInstall.DeploymentMethod
            };
            await mods.UpsertAsync(oldMod);
            var deploymentPath = Assert.Single(firstInstall.CopiedFiles);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(deploymentPath));

            var bagRepository = new SqliteBagRepository(paths);
            var bagId = Guid.NewGuid();
            var snapshotId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var activeBag = new Bag
            {
                Id = bagId,
                GameId = game.Id,
                Name = "Synthetic active BAG",
                IsActive = true,
                Mods =
                [
                    new BagModEntry
                    {
                        ModId = oldMod.Id,
                        SavedName = oldMod.Name,
                        SavedVersion = oldMod.Version,
                        IsActive = true,
                        State = BagModState.Available
                    }
                ],
                CreatedAt = now,
                ModifiedAt = now
            };
            await bagRepository.UpsertAsync(activeBag);
            await bagRepository.SaveSwitchStateAsync(game.Id, bagId, snapshotId);

            var withdrew = await library.DisableAsync(oldMod);
            Assert.Equal("WYŁĄCZONY", withdrew.Status);
            Assert.False(File.Exists(deploymentPath));
            File.Delete(storedOldArchive);

            var updatedSourceFile = Path.Combine(root, "source-new.pck");
            await WriteSyntheticGodotZipAsync(updatedSourceFile, "synthetic updated PCK payload");
            var updatedArchive = await warehouse.StoreArchiveAsync(
                game,
                oldMod with { Version = "2.0", ArchivePath = null },
                updatedSourceFile);
            var partiallyUpdatedMod = oldMod with
            {
                Version = "2.0",
                ArchivePath = updatedArchive,
                ArchiveSize = new FileInfo(updatedArchive).Length,
                Status = "WYŁĄCZONY",
                CopiedFilesJson = "[]",
                BackupFilesJson = "[]",
                DeploymentFilesJson = "[]",
                DeploymentMethod = "Nieznana"
            };
            await mods.UpsertAsync(partiallyUpdatedMod);

            var transactionId = Guid.NewGuid();
            var transactionDirectory = Path.Combine(
                paths.BackupsDirectory, "Updates", game.Id.ToString("N"),
                oldMod.Id.ToString("N"), transactionId.ToString("N"));
            Directory.CreateDirectory(transactionDirectory);
            var previousBackup = Path.Combine(transactionDirectory, "previous.archive");
            await File.WriteAllBytesAsync(previousBackup, originalBytes);
            var oldWorkDirectory = ModLibraryService.GetWorkDirectory(storedOldArchive, false);
            var workBackupDirectory = Path.Combine(transactionDirectory, "previous-work");
            Directory.CreateDirectory(workBackupDirectory);
            var workManifestEntries = new List<object>();
            foreach (var sourcePath in Directory.EnumerateFiles(oldWorkDirectory, "*", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(oldWorkDirectory, sourcePath);
                var backupPath = Path.Combine(workBackupDirectory, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                File.Copy(sourcePath, backupPath);
                var bytes = await File.ReadAllBytesAsync(sourcePath);
                workManifestEntries.Add(new
                {
                    RelativePath = relativePath,
                    Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                    Size = bytes.LongLength
                });
            }
            var workManifestPath = Path.Combine(transactionDirectory, "previous-work.json");
            await File.WriteAllTextAsync(workManifestPath, JsonSerializer.Serialize(workManifestEntries));
            var cleanConflictSnapshot = new ModConflictCheckRecord
            {
                GameId = game.Id,
                Status = ModConflictCheckStatus.Clean,
                Snapshot = "synthetic-clean",
                CheckedAt = now
            };
            var loadOrderSnapshot = new ModLoadOrderRecord
            {
                GameId = game.Id,
                Engine = "GE",
                Status = ModLoadOrderStatus.NotRequired,
                Snapshot = "synthetic-not-required",
                EvaluatedAt = now
            };
            var transaction = new ModUpdateTransaction
            {
                Id = transactionId,
                GameId = game.Id,
                ModId = oldMod.Id,
                ModName = oldMod.Name,
                State = ModUpdateTransactionState.Mutating,
                BackupDirectory = transactionDirectory,
                OldModJson = JsonSerializer.Serialize(oldMod),
                OldSourceJson = JsonSerializer.Serialize(new ModConnectSource
                {
                    ModId = oldMod.Id,
                    GameId = game.Id,
                    Platform = ConnectPlatform.Thunderstore,
                    Status = ConnectSourceStatus.Manual,
                    RecognitionMethod = ConnectRecognitionMethod.Manual,
                    PackageId = "synthetic-community/synthetic-mod",
                    LastVerifiedAt = now
                }),
                OldArchivePath = storedOldArchive,
                OldArchiveSha256 = Convert.ToHexString(SHA256.HashData(originalBytes)).ToLowerInvariant(),
                OldWorkDirectory = oldWorkDirectory,
                OldWorkBackupDirectory = workBackupDirectory,
                WorkManifestPath = workManifestPath,
                BagsSnapshotJson = JsonSerializer.Serialize(new[] { activeBag }),
                ConflictSnapshotJson = JsonSerializer.Serialize(cleanConflictSnapshot),
                LoadOrderSnapshotJson = JsonSerializer.Serialize(loadOrderSnapshot),
                WasActive = true,
                StartedAt = now,
                UpdatedAt = now
            };
            var transactionRepository = new SqliteModUpdateTransactionRepository(paths);
            await transactionRepository.SaveAsync(transaction);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
            Assert.False(File.Exists(deploymentPath));
            Assert.False(File.Exists(storedOldArchive));

            SqliteConnection.ClearAllPools();
            var restartedPaths = new AppDataPaths(Path.Combine(root, "relay-data"));
            var restartedGames = new SqliteGameRepository(restartedPaths);
            var restartedMods = new SqliteModRepository(restartedPaths);
            var restartedTransactions = new SqliteModUpdateTransactionRepository(restartedPaths);
            var restartedOperations = new GameOperationState();
            var restartedWarehouse = new ModWarehouseService(restartedPaths);
            var restartedShield = DispatchProxy.Create<IRelayShieldService, SuccessfulRecoveryProxy>();
            var restartedLibrary = new ModLibraryService(
                restartedPaths,
                warehouse: restartedWarehouse,
                relayShield: restartedShield,
                gameRepository: restartedGames,
                gameOperations: restartedOperations,
                runningGameDetector: DispatchProxy.Create<IRunningGameDetector, SuccessfulRecoveryProxy>(),
                modRepository: restartedMods);
            var restartedService = new ModUpdateApplyService(
                restartedGames,
                restartedMods,
                restartedMods,
                UnusedProxy<IConnectService>(),
                UnusedProxy<IModUpdateDownloadService>(),
                new NoOpRecoveryUpdateDetectionService(),
                restartedLibrary,
                restartedWarehouse,
                restartedOperations,
                DispatchProxy.Create<IRunningGameDetector, SuccessfulRecoveryProxy>(),
                DispatchProxy.Create<ISafeScanService, SuccessfulRecoveryProxy>(),
                DispatchProxy.Create<IModDependencyCheckService, SuccessfulRecoveryProxy>(),
                DispatchProxy.Create<IModConflictCheckService, SuccessfulRecoveryProxy>(),
                updateTransactions: restartedTransactions,
                appDataPaths: restartedPaths,
                bags: new BagService(bags: new SqliteBagRepository(restartedPaths), mods: restartedMods),
                loadOrders: DispatchProxy.Create<IModLoadOrderService, SuccessfulRecoveryProxy>(),
                relayShield: restartedShield);

            var recovery = Assert.Single(await restartedService.RecoverInterruptedUpdatesAsync());

            Assert.True(recovery.RollbackCompleted, recovery.Description);
            Assert.Equal(ModUpdateTransactionState.Recovered,
                (await restartedTransactions.GetLatestCompletedAsync(game.Id, oldMod.Id))!.State);
            var restoredMod = Assert.Single(await restartedMods.GetByGameAsync(game.Id));
            Assert.Equal(oldMod.Id, restoredMod.Id);
            Assert.Equal(oldMod.Version, restoredMod.Version);
            Assert.Equal("AKTYWNY", restoredMod.Status);
            Assert.Equal(storedOldArchive, restoredMod.ArchivePath);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(storedOldArchive));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(deploymentPath));
            Assert.Equal("independent original game content", await File.ReadAllTextAsync(independentPath));

            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = restartedPaths.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT COUNT(*), MAX(Sha256), MAX(Size), MAX(SourcePath), MAX(DestinationPath)
                    FROM DeploymentRegistry WHERE GameId = $gameId AND ModId = $modId;
                    """;
                command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                command.Parameters.AddWithValue("$modId", oldMod.Id.ToString("D"));
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal(Convert.ToHexString(SHA256.HashData(originalBytes)).ToLowerInvariant(), reader.GetString(1));
                Assert.Equal(originalBytes.Length, reader.GetInt64(2));
                Assert.Equal(storedOldArchive, reader.GetString(3));
                Assert.Equal(deploymentPath, reader.GetString(4));
            }

            var persistedBags = await new SqliteBagRepository(restartedPaths).GetByGameAsync(game.Id);
            var restoredBag = Assert.Single(persistedBags);
            Assert.Equal(bagId, restoredBag.Id);
            Assert.True(restoredBag.IsActive);
            var restoredBagEntry = Assert.Single(restoredBag.Mods);
            Assert.Equal(oldMod.Id, restoredBagEntry.ModId);
            Assert.Equal(BagModState.Available, restoredBagEntry.State);
            Assert.True(restoredBagEntry.IsActive);
            var switchState = await new SqliteBagRepository(restartedPaths).GetSwitchStateAsync(game.Id);
            Assert.Equal(bagId, switchState!.ActiveBagId);
            Assert.Equal(snapshotId, switchState.PreviousSnapshotId);
            Assert.Equal(
                deploymentPath,
                Assert.Single(Directory.EnumerateFiles(Path.Combine(gameDirectory, "mods-unpacked"))));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessCrashAfterMutatingAndFirstWithdrawalRecoversInFreshProcess()
    {
        var mode = Environment.GetEnvironmentVariable("RELAY_TEST_164_UPDATE_CRASH_MODE");
        var workerRoot = Environment.GetEnvironmentVariable("RELAY_TEST_164_UPDATE_CRASH_ROOT");
        if (mode == "apply")
        {
            Assert.False(string.IsNullOrWhiteSpace(workerRoot));
            await RunUpdateCrashWorkerAsync(workerRoot!);
            return;
        }
        if (mode == "recover")
        {
            Assert.False(string.IsNullOrWhiteSpace(workerRoot));
            await RunUpdateRecoveryWorkerAsync(workerRoot!);
            return;
        }
        if (mode == "verify")
        {
            Assert.False(string.IsNullOrWhiteSpace(workerRoot));
            await RunUpdateRecoveryVerificationWorkerAsync(workerRoot!);
            return;
        }
        Assert.Null(mode);

        var root = Path.Combine(Path.GetTempPath(), "RelayProcessCrashUpdateRecovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        CrashTestProcess? applyWorker = null;
        CrashTestProcess? recoveryWorker = null;
        CrashTestProcess? verificationWorker = null;
        try
        {
            applyWorker = StartCrashTestWorker(root, "apply");
            var markerPath = Path.Combine(root, "withdrawal-paused.json");
            await WaitForFileOrExitAsync(applyWorker.Process, markerPath, TimeSpan.FromSeconds(120));
            if (!File.Exists(markerPath))
            {
                if (!applyWorker.Process.HasExited)
                {
                    applyWorker.Process.Kill(entireProcessTree: true);
                    Assert.True(await WaitForExitAsync(applyWorker.Process, TimeSpan.FromSeconds(30)),
                        "The isolated update worker could not be stopped after timeout.");
                }
                var output = await ReadCrashTestOutputAsync(applyWorker);
                throw new Xunit.Sdk.XunitException(
                    $"The child update process did not reach the post-withdrawal checkpoint. {output}");
            }

            var fixture = await ReadCrashFixtureAsync(root);
            var marker = JsonSerializer.Deserialize<UpdateCrashMarker>(
                await File.ReadAllTextAsync(markerPath))
                ?? throw new InvalidDataException("The update worker checkpoint marker is empty.");
            Assert.NotEqual(Environment.ProcessId, marker.WorkerProcessId);
            Assert.Equal(nameof(ModUpdateApplyPhase.Installing), marker.Phase);
            Assert.False(applyWorker.Process.HasExited);

            var paths = new AppDataPaths(fixture.DataRoot);
            var transactionRepository = new SqliteModUpdateTransactionRepository(paths);
            var pending = Assert.Single(await transactionRepository.GetPendingAsync());
            Assert.Equal(ModUpdateTransactionState.Mutating, pending.State);
            Assert.Null(await transactionRepository.GetLatestCompletedAsync(fixture.GameId, fixture.ModId));
            Assert.All(fixture.DeploymentSha256.Keys, path => Assert.False(File.Exists(path)));
            Assert.Equal(
                fixture.NewVersion,
                Assert.Single(await new SqliteModRepository(paths).GetByGameAsync(fixture.GameId)).Version);
            Assert.Equal(
                fixture.IndependentFileSha256,
                await CalculateFileSha256Async(fixture.IndependentFilePath));

            applyWorker.Process.Kill(entireProcessTree: true);
            Assert.True(await WaitForExitAsync(applyWorker.Process, TimeSpan.FromSeconds(30)));
            Assert.NotEqual(0, applyWorker.Process.ExitCode);
            await ReadCrashTestOutputAsync(applyWorker);
            SqliteConnection.ClearAllPools();

            recoveryWorker = StartCrashTestWorker(root, "recover");
            var recoveryExited = await WaitForExitAsync(recoveryWorker.Process, TimeSpan.FromSeconds(120));
            if (!recoveryExited)
            {
                recoveryWorker.Process.Kill(entireProcessTree: true);
                Assert.True(await WaitForExitAsync(recoveryWorker.Process, TimeSpan.FromSeconds(30)),
                    "The isolated recovery worker could not be stopped after timeout.");
            }
            var recoveryOutput = await ReadCrashTestOutputAsync(recoveryWorker);
            Assert.True(recoveryExited, recoveryOutput);
            Assert.True(recoveryWorker.Process.ExitCode == 0, recoveryOutput);
            var recovery = await ReadWorkerResultAsync<UpdateRecoveryWorkerResult>(
                root, "recovery-result.json");
            Assert.True(recovery.RollbackCompleted, recovery.Description);
            Assert.NotEqual(marker.WorkerProcessId, recovery.ProcessId);

            verificationWorker = StartCrashTestWorker(root, "verify");
            var verificationExited = await WaitForExitAsync(verificationWorker.Process, TimeSpan.FromSeconds(120));
            if (!verificationExited)
            {
                verificationWorker.Process.Kill(entireProcessTree: true);
                Assert.True(await WaitForExitAsync(verificationWorker.Process, TimeSpan.FromSeconds(30)),
                    "The isolated verification worker could not be stopped after timeout.");
            }
            var verificationOutput = await ReadCrashTestOutputAsync(verificationWorker);
            Assert.True(verificationExited, verificationOutput);
            Assert.True(verificationWorker.Process.ExitCode == 0, verificationOutput);
            var verification = await ReadWorkerResultAsync<UpdateRecoveryVerificationResult>(
                root, "verification-result.json");
            Assert.True(verification.StateVerified);
            Assert.Equal(0, verification.PendingTransactions);
            Assert.NotEqual(recovery.ProcessId, verification.ProcessId);
        }
        finally
        {
            await StopCrashTestWorkerAsync(applyWorker);
            await StopCrashTestWorkerAsync(recoveryWorker);
            await StopCrashTestWorkerAsync(verificationWorker);
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NormalAppStartupAttemptsMutatingUpdateRecoveryOnFirstAndSecondStart()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), "RelayAppStartupUpdateRecovery", Guid.NewGuid().ToString("N"));
        var checkpointRoot = Path.Combine(root, "checkpoint-copy");
        Directory.CreateDirectory(root);
        try
        {
            var fixtureWithService = await CreateUpdateCrashFixtureAsync(root);
            var fixture = fixtureWithService.Descriptor;
            var paths = new AppDataPaths(fixture.DataRoot);
            var capture = new CaptureUpdateCheckpointProgress(
                paths.RootDirectory,
                Path.GetDirectoryName(fixture.IndependentFilePath)!,
                checkpointRoot);
            var applyResult = await fixtureWithService.Service.ApplyAsync(
                fixtureWithService.Update,
                fixtureWithService.NewArchiveSourcePath,
                capture);

            Assert.True(capture.Captured);
            Assert.True(applyResult.Succeeded, applyResult.Message);
            SqliteConnection.ClearAllPools();
            ReplaceSyntheticDirectory(
                Path.Combine(checkpointRoot, "appdata"),
                paths.RootDirectory);
            ReplaceSyntheticDirectory(
                Path.Combine(checkpointRoot, "game"),
                Path.GetDirectoryName(fixture.IndependentFilePath)!);
            await AssertInterruptedUpdateCheckpointAsync(paths, fixture);

            var localAppDataRelayRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Relay");
            Assert.True(
                Directory.Exists(localAppDataRelayRoot),
                "BLOCKED: app startup would create a directory outside the isolated synthetic data root.");
            var appPath = GetRelayAppExecutable();
            var firstAttempt = await StartAndAwaitAppRecoveryAsync(appPath, root, paths, fixture);
            if (firstAttempt.State == ModUpdateTransactionState.Recovered)
            {
                await VerifyRecoveredUpdateStateAsync(paths, fixture);
                var secondAttempt = await StartAndAwaitAppRecoveryAsync(
                    appPath, root, paths, fixture, firstAttempt.UpdatedAt);
                Assert.Equal(firstAttempt.Id, secondAttempt.Id);
                Assert.Equal(ModUpdateTransactionState.Recovered, secondAttempt.State);
                await VerifyRecoveredUpdateStateAsync(paths, fixture);
            }
            else
            {
                Assert.Equal(ModUpdateTransactionState.RecoveryFailed, firstAttempt.State);
                Assert.Contains("R SHIELD", firstAttempt.ErrorMessage, StringComparison.OrdinalIgnoreCase);
                await AssertFailedStartupRecoveryStateAsync(paths, fixture, firstAttempt);
                var firstScanCount = await CountPreviousArchiveScansAsync(paths, firstAttempt);

                var secondAttempt = await StartAndAwaitAppRecoveryAsync(
                    appPath, root, paths, fixture, firstAttempt.UpdatedAt);
                Assert.Equal(firstAttempt.Id, secondAttempt.Id);
                Assert.Equal(ModUpdateTransactionState.RecoveryFailed, secondAttempt.State);
                Assert.Contains("R SHIELD", secondAttempt.ErrorMessage, StringComparison.OrdinalIgnoreCase);
                await AssertFailedStartupRecoveryStateAsync(paths, fixture, secondAttempt);
                Assert.True(
                    await CountPreviousArchiveScansAsync(paths, secondAttempt) > firstScanCount,
                    "The second normal start did not retry the real SHIELD check.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<ModUpdateTransaction> StartAndAwaitAppRecoveryAsync(
        string appPath,
        string testRoot,
        AppDataPaths paths,
        UpdateCrashFixture fixture,
        DateTimeOffset? previousAttemptUpdatedAt = null)
    {
        var startupSamplesBefore = await GetRelayStartupSampleCountAsync(paths);
        var app = IsolatedDesktopRelayProcess.Start(appPath, paths.RootDirectory, testRoot);
        try
        {
            var transactionRepository = new SqliteModUpdateTransactionRepository(paths);
            var deadline = Stopwatch.StartNew();
            ModUpdateTransaction? attempt = null;
            while (deadline.Elapsed < TimeSpan.FromSeconds(45))
            {
                if (!app.IsRunning)
                {
                    var logPath = paths.LogPath;
                    var log = File.Exists(logPath)
                        ? await File.ReadAllTextAsync(logPath)
                        : "No isolated Relay log was written.";
                    throw new Xunit.Sdk.XunitException(
                        $"Relay exited before startup recovery completed. {log}");
                }

                attempt = await transactionRepository.GetLatestCompletedAsync(
                    fixture.GameId,
                    fixture.ModId);
                attempt ??= (await transactionRepository.GetPendingAsync())
                    .FirstOrDefault(transaction => transaction.GameId == fixture.GameId
                        && transaction.ModId == fixture.ModId);
                var startupCompleted = await GetRelayStartupSampleCountAsync(paths) > startupSamplesBefore;
                if (startupCompleted && attempt?.State == ModUpdateTransactionState.Recovered)
                {
                    break;
                }
                if (startupCompleted
                    && attempt?.State == ModUpdateTransactionState.RecoveryFailed
                    && (previousAttemptUpdatedAt is null
                        || attempt.UpdatedAt > previousAttemptUpdatedAt.Value))
                    break;

                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }

            if (attempt is null
                || attempt.State is not (ModUpdateTransactionState.Recovered or ModUpdateTransactionState.RecoveryFailed))
            {
                var pending = await transactionRepository.GetPendingAsync();
                var pendingSummary = string.Join(
                    "; ",
                    pending.Select(transaction => $"{transaction.State}: {transaction.ErrorMessage}"));
                var logPath = paths.LogPath;
                var log = File.Exists(logPath)
                    ? await File.ReadAllTextAsync(logPath)
                    : "No isolated Relay log was written.";
                throw new Xunit.Sdk.XunitException(
                    $"Normal Relay startup did not recover the pending update transaction. "
                    + $"Pending=[{pendingSummary}]. Isolated log: {log}");
            }
            Assert.True(app.IsRunning, "Relay must remain running after startup recovery.");
            Assert.Equal(0, app.OwnedWindowCountOnCurrentDesktop);
            return attempt;
        }
        finally
        {
            app.Dispose();
        }
    }

    private static async Task<int> GetRelayStartupSampleCountAsync(AppDataPaths paths)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM DiagnosticsPerformanceSamples
            WHERE Operation = 'RelayStartup'
              AND Stage = 'DatabaseAndViewModelInitialization';
            """;
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string?> ReadInstallTransactionStateAsync(
        AppDataPaths paths,
        Guid transactionId)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT State
            FROM InstallTransactions
            WHERE TransactionId = $transactionId;
            """;
        command.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
        return Convert.ToString(await command.ExecuteScalarAsync());
    }

    private static async Task<string?> ReadSafeScanSessionStateAsync(
        AppDataPaths paths,
        Guid gameId)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.ShieldDatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT State
            FROM SafeScanSessions
            WHERE GameId = $gameId
            ORDER BY UpdatedAt DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        return Convert.ToString(await command.ExecuteScalarAsync());
    }

    private static async Task AssertInterruptedUpdateCheckpointAsync(
        AppDataPaths paths,
        UpdateCrashFixture fixture)
    {
        var transactions = new SqliteModUpdateTransactionRepository(paths);
        var pending = Assert.Single(await transactions.GetPendingAsync());
        Assert.Equal(ModUpdateTransactionState.Mutating, pending.State);
        Assert.Null(await transactions.GetLatestCompletedAsync(fixture.GameId, fixture.ModId));
        Assert.All(fixture.DeploymentSha256.Keys, path => Assert.False(File.Exists(path)));
        Assert.Equal(
            fixture.NewVersion,
            Assert.Single(await new SqliteModRepository(paths).GetByGameAsync(fixture.GameId)).Version);
        Assert.Equal(
            fixture.IndependentFileSha256,
            await CalculateFileSha256Async(fixture.IndependentFilePath));
    }

    private static async Task AssertFailedStartupRecoveryStateAsync(
        AppDataPaths paths,
        UpdateCrashFixture fixture,
        ModUpdateTransaction expected)
    {
        var pending = Assert.Single(await new SqliteModUpdateTransactionRepository(paths).GetPendingAsync());
        Assert.Equal(expected.Id, pending.Id);
        Assert.Equal(ModUpdateTransactionState.RecoveryFailed, pending.State);
        Assert.All(fixture.DeploymentSha256.Keys, path => Assert.False(File.Exists(path)));
        Assert.Equal(
            fixture.NewVersion,
            Assert.Single(await new SqliteModRepository(paths).GetByGameAsync(fixture.GameId)).Version);
        Assert.Equal(
            fixture.IndependentFileSha256,
            await CalculateFileSha256Async(fixture.IndependentFilePath));
        await AssertNoDeploymentRegistryEntriesAsync(paths, fixture);

        var bags = new SqliteBagRepository(paths);
        var bag = Assert.Single(await bags.GetByGameAsync(fixture.GameId));
        Assert.Equal(fixture.BagId, bag.Id);
        Assert.True(bag.IsActive);
        Assert.True(Assert.Single(bag.Mods).IsActive);
        var switchState = await bags.GetSwitchStateAsync(fixture.GameId);
        Assert.Equal(fixture.BagId, switchState!.ActiveBagId);
        Assert.Equal(fixture.SnapshotId, switchState.PreviousSnapshotId);
    }

    private static async Task<int> CountPreviousArchiveScansAsync(
        AppDataPaths paths,
        ModUpdateTransaction transaction)
    {
        var previousArchive = Path.Combine(transaction.BackupDirectory, "previous.archive");
        var scans = await new RelayShieldService(paths).GetHistoryAsync(limit: 1000);
        var matching = scans.Where(scan => string.Equals(
            Path.GetFullPath(scan.TargetPath),
            Path.GetFullPath(previousArchive),
            StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.NotEmpty(matching);
        Assert.All(matching, scan => Assert.False(
            scan.Status.Equals("CLEAN", StringComparison.OrdinalIgnoreCase)
            && scan.ExitCode == 0
            && scan.DetectedThreats.Count == 0));
        return matching.Length;
    }

    private static async Task AssertNoDeploymentRegistryEntriesAsync(
        AppDataPaths paths,
        UpdateCrashFixture fixture)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM DeploymentRegistry
            WHERE GameId = $gameId AND ModId = $modId;
            """;
        command.Parameters.AddWithValue("$gameId", fixture.GameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", fixture.ModId.ToString("D"));
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    private static string GetRelayAppExecutable()
    {
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var appPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../Relay.App/bin",
            configuration,
            "net10.0",
            "Relay.App.exe"));
        return File.Exists(appPath)
            ? appPath
            : throw new FileNotFoundException("The normally built Relay.App.exe is missing.", appPath);
    }

    private static void CopySyntheticDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Refusing to copy a reparse point in the synthetic checkpoint: {entry}");
            var target = Path.Combine(destination, Path.GetFileName(entry));
            if (Directory.Exists(entry))
                CopySyntheticDirectory(entry, target);
            else
                File.Copy(entry, target, overwrite: false);
        }
    }

    private static void ReplaceSyntheticDirectory(string snapshot, string destination)
    {
        if (Directory.Exists(destination))
            Directory.Delete(destination, recursive: true);
        CopySyntheticDirectory(snapshot, destination);
    }

    private static async Task RunUpdateCrashWorkerAsync(string root)
    {
        var fixture = await CreateUpdateCrashFixtureAsync(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "fixture.json"),
            JsonSerializer.Serialize(fixture.Descriptor));

        var result = await fixture.Service.ApplyAsync(
            fixture.Update,
            fixture.NewArchiveSourcePath,
            new PauseAfterWithdrawalProgress(
                Path.Combine(root, "withdrawal-paused.json"),
                Environment.ProcessId));
        throw new InvalidOperationException(
            $"The child update process left the expected pause before being terminated: {result.Message}");
    }

    private static async Task RunUpdateRecoveryWorkerAsync(string root)
    {
        var fixture = await ReadCrashFixtureAsync(root);
        var paths = new AppDataPaths(fixture.DataRoot);
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        var service = CreateCrashRecoveryService(paths);

        var results = await service.RecoverInterruptedUpdatesAsync();
        var recovery = Assert.Single(results);
        Assert.True(recovery.RollbackCompleted, recovery.Description);
        await VerifyRecoveredUpdateStateAsync(paths, fixture);
        Assert.Empty(await new SqliteModUpdateTransactionRepository(paths).GetPendingAsync());

        await File.WriteAllTextAsync(
            Path.Combine(root, "recovery-result.json"),
            JsonSerializer.Serialize(new UpdateRecoveryWorkerResult(
                Environment.ProcessId,
                recovery.RollbackCompleted == true,
                recovery.Description)));
    }

    private static async Task RunUpdateRecoveryVerificationWorkerAsync(string root)
    {
        var fixture = await ReadCrashFixtureAsync(root);
        var paths = new AppDataPaths(fixture.DataRoot);
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        var service = CreateCrashRecoveryService(paths);
        Assert.Empty(await service.RecoverInterruptedUpdatesAsync());
        await VerifyRecoveredUpdateStateAsync(paths, fixture);
        var pending = await new SqliteModUpdateTransactionRepository(paths).GetPendingAsync();
        Assert.Empty(pending);

        await File.WriteAllTextAsync(
            Path.Combine(root, "verification-result.json"),
            JsonSerializer.Serialize(new UpdateRecoveryVerificationResult(
                Environment.ProcessId,
                StateVerified: true,
                PendingTransactions: pending.Count)));
    }

    private static async Task<UpdateCrashWorkerFixture> CreateUpdateCrashFixtureAsync(string root)
    {
        Directory.CreateDirectory(root);
        var dataRoot = Path.Combine(root, "relay-data");
        var paths = new AppDataPaths(dataRoot);
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        var gameDirectory = Path.Combine(root, "synthetic-game");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "mods-unpacked"));
        var independentFilePath = Path.Combine(gameDirectory, "game.pck");
        await File.WriteAllBytesAsync(independentFilePath, "independent synthetic game file"u8.ToArray());
        var game = new Game
        {
            Name = "Synthetic Godot process-recovery game",
            InstallPath = gameDirectory,
            EngineName = "Godot",
            EngineStatus = "GE"
        };
        var games = new SqliteGameRepository(paths);
        await games.UpsertAsync(game);
        var mods = new SqliteModRepository(paths);
        var operations = new GameOperationState();
        var warehouse = new ModWarehouseService(paths);
        var shield = DispatchProxy.Create<IRelayShieldService, SuccessfulRecoveryProxy>();
        var library = new ModLibraryService(
            paths,
            warehouse: warehouse,
            relayShield: shield,
            gameRepository: games,
            gameOperations: operations,
            modRepository: mods);

        var oldArchiveSourcePath = Path.Combine(root, "synthetic-old.zip");
        await WriteSyntheticUpdateArchiveAsync(oldArchiveSourcePath, "1.0.0", "previous synthetic deployment");
        await library.ImportAsync(
            game.Id,
            game.Name,
            gameDirectory,
            oldArchiveSourcePath);
        var oldMod = Assert.Single(await mods.GetByGameAsync(game.Id));
        oldMod = oldMod with { Name = "Synthetic update mod", Version = "1.0.0" };
        await mods.UpsertAsync(oldMod);
        Assert.True(library.IsIdentityCurrent(oldMod), oldMod.Identity?.MetadataWarning);

        var installed = await library.InstallAsync(oldMod, gameDirectory);
        Assert.Equal("AKTYWNY", installed.Status);
        Assert.NotEmpty(installed.DeploymentFiles);
        oldMod = oldMod with
        {
            Status = installed.Status,
            CopiedFilesJson = JsonSerializer.Serialize(installed.CopiedFiles),
            BackupFilesJson = JsonSerializer.Serialize(installed.BackupFiles),
            DeploymentFilesJson = JsonSerializer.Serialize(installed.DeploymentFiles),
            DeploymentMethod = installed.DeploymentMethod
        };
        await mods.UpsertAsync(oldMod);

        var deploymentSha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var deployment in installed.DeploymentFiles)
        {
            AssertPathWithin(gameDirectory, deployment.DestinationPath);
            deploymentSha256.Add(
                deployment.DestinationPath,
                await CalculateFileSha256Async(deployment.DestinationPath));
        }
        Assert.NotEmpty(deploymentSha256);

        var workDirectory = ModLibraryService.GetWorkDirectory(oldMod.ArchivePath!, false);
        var workSha256 = await GetDirectoryFileHashesAsync(workDirectory);
        var oldArchiveSha256 = await CalculateFileSha256Async(oldMod.ArchivePath!);
        var bagRepository = new SqliteBagRepository(paths);
        var bagId = Guid.NewGuid();
        var snapshotId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var activeBag = new Bag
        {
            Id = bagId,
            GameId = game.Id,
            Name = "Synthetic active recovery BAG",
            IsActive = true,
            Mods =
            [
                new BagModEntry
                {
                    ModId = oldMod.Id,
                    SavedName = oldMod.Name,
                    SavedVersion = oldMod.Version,
                    IsActive = true,
                    State = BagModState.Available
                }
            ],
            CreatedAt = now,
            ModifiedAt = now
        };
        await bagRepository.UpsertAsync(activeBag);
        await bagRepository.SaveSwitchStateAsync(game.Id, bagId, snapshotId);

        var source = new ModConnectSource
        {
            ModId = oldMod.Id,
            GameId = game.Id,
            Platform = ConnectPlatform.Thunderstore,
            PlatformGameId = "synthetic-game",
            PlatformModId = "synthetic-mod",
            PackageId = "SyntheticCommunity-SyntheticMod",
            InstalledVersion = oldMod.Version,
            RecognitionMethod = ConnectRecognitionMethod.Manual,
            Status = ConnectSourceStatus.Manual,
            LastVerifiedAt = now
        };
        await mods.SetManualSourceAsync(source);
        var newArchiveSourcePath = Path.Combine(root, "synthetic-new.zip");
        await WriteSyntheticUpdateArchiveAsync(newArchiveSourcePath, "2.0.0", "updated synthetic deployment");
        var update = new ModUpdateNotification
        {
            Id = "synthetic-process-recovery-update",
            GameId = game.Id,
            ModId = oldMod.Id,
            GameName = game.Name,
            ModName = oldMod.Name,
            Platform = source.Platform,
            SourceSignature = "synthetic-source-signature",
            InstalledVersion = oldMod.Version!,
            AvailableVersion = "2.0.0",
            AvailableFileId = "synthetic-update-file",
            Status = ModUpdateStatus.UpdateAvailable,
            GameCompatibility = ModUpdateCompatibility.Compatible,
            LoaderCompatibility = ModUpdateCompatibility.Compatible,
            FirstSeenAt = now,
            UpdatedAt = now
        };
        var confirmedMatch = source with
        {
            Status = ConnectSourceStatus.Confirmed,
            RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
            InstalledVersion = update.AvailableVersion,
            DownloadedFileId = update.AvailableFileId,
            LastVerifiedAt = now
        };
        var connect = DispatchProxy.Create<IConnectService, ProcessCrashConnectProxy>();
        ((ProcessCrashConnectProxy)(object)connect).ConfirmedMatch = confirmedMatch;
        var detection = new ProcessCrashUpdateDetectionService(update);
        var running = DispatchProxy.Create<IRunningGameDetector, SuccessfulRecoveryProxy>();
        var safeScan = DispatchProxy.Create<ISafeScanService, SuccessfulRecoveryProxy>();
        var dependencies = DispatchProxy.Create<IModDependencyCheckService, SuccessfulRecoveryProxy>();
        var conflicts = DispatchProxy.Create<IModConflictCheckService, SuccessfulRecoveryProxy>();
        var loadOrders = DispatchProxy.Create<IModLoadOrderService, SuccessfulRecoveryProxy>();
        var configurations = new ModConfigurationService(
            paths,
            games,
            mods,
            library,
            new ModShieldResults(paths),
            running,
            operations);
        var service = new ModUpdateApplyService(
            games,
            mods,
            mods,
            connect,
            UnusedProxy<IModUpdateDownloadService>(),
            detection,
            library,
            warehouse,
            operations,
            running,
            safeScan,
            dependencies,
            conflicts,
            updateTransactions: new SqliteModUpdateTransactionRepository(paths),
            appDataPaths: paths,
            configurations: configurations,
            bags: new BagService(bags: bagRepository, mods: mods),
            loadOrders: loadOrders,
            relayShield: shield);
        var fixture = new UpdateCrashFixture(
            dataRoot,
            game.Id,
            oldMod.Id,
            bagId,
            snapshotId,
            oldMod.Version!,
            update.AvailableVersion,
            oldMod.ArchivePath!,
            oldArchiveSha256,
            workDirectory,
            workSha256,
            deploymentSha256,
            independentFilePath,
            await CalculateFileSha256Async(independentFilePath),
            Path.Combine(root, "withdrawal-paused.json"));
        return new UpdateCrashWorkerFixture(fixture, service, update, newArchiveSourcePath);
    }

    private static ModUpdateApplyService CreateCrashRecoveryService(AppDataPaths paths)
    {
        var games = new SqliteGameRepository(paths);
        var mods = new SqliteModRepository(paths);
        var operations = new GameOperationState();
        var warehouse = new ModWarehouseService(paths);
        var shield = DispatchProxy.Create<IRelayShieldService, SuccessfulRecoveryProxy>();
        var running = DispatchProxy.Create<IRunningGameDetector, SuccessfulRecoveryProxy>();
        var safeScan = DispatchProxy.Create<ISafeScanService, SuccessfulRecoveryProxy>();
        var dependencies = DispatchProxy.Create<IModDependencyCheckService, SuccessfulRecoveryProxy>();
        var conflicts = DispatchProxy.Create<IModConflictCheckService, SuccessfulRecoveryProxy>();
        var loadOrders = DispatchProxy.Create<IModLoadOrderService, SuccessfulRecoveryProxy>();
        var library = new ModLibraryService(
            paths,
            warehouse: warehouse,
            relayShield: shield,
            gameRepository: games,
            gameOperations: operations,
            runningGameDetector: running,
            modRepository: mods);
        return new ModUpdateApplyService(
            games,
            mods,
            mods,
            UnusedProxy<IConnectService>(),
            UnusedProxy<IModUpdateDownloadService>(),
            new NoOpRecoveryUpdateDetectionService(),
            library,
            warehouse,
            operations,
            running,
            safeScan,
            dependencies,
            conflicts,
            updateTransactions: new SqliteModUpdateTransactionRepository(paths),
            appDataPaths: paths,
            bags: new BagService(bags: new SqliteBagRepository(paths), mods: mods),
            loadOrders: loadOrders,
            relayShield: shield);
    }

    private static async Task VerifyRecoveredUpdateStateAsync(
        AppDataPaths paths,
        UpdateCrashFixture fixture)
    {
        var games = new SqliteGameRepository(paths);
        var mods = new SqliteModRepository(paths);
        var game = Assert.Single(await games.GetAllAsync(), candidate => candidate.Id == fixture.GameId);
        var mod = Assert.Single(await mods.GetByGameAsync(fixture.GameId));
        Assert.Equal(fixture.ModId, mod.Id);
        Assert.Equal(fixture.OldVersion, mod.Version);
        Assert.Equal("AKTYWNY", mod.Status);
        Assert.Equal(fixture.OldArchiveSha256, await CalculateFileSha256Async(fixture.OldArchivePath));
        foreach (var (path, expectedHash) in fixture.WorkSha256)
            Assert.Equal(expectedHash, await CalculateFileSha256Async(path));
        foreach (var (path, expectedHash) in fixture.DeploymentSha256)
            Assert.Equal(expectedHash, await CalculateFileSha256Async(path));
        Assert.Equal(
            fixture.IndependentFileSha256,
            await CalculateFileSha256Async(fixture.IndependentFilePath));

        var library = new ModLibraryService(
            paths,
            warehouse: new ModWarehouseService(paths),
            relayShield: DispatchProxy.Create<IRelayShieldService, SuccessfulRecoveryProxy>(),
            gameRepository: games,
            gameOperations: new GameOperationState(),
            runningGameDetector: DispatchProxy.Create<IRunningGameDetector, SuccessfulRecoveryProxy>(),
            modRepository: mods);
        var deployment = await library.VerifyDeploymentStateAsync(game, [mod]);
        Assert.True(Directory.Exists(fixture.WorkDirectory));
        Assert.DoesNotContain(deployment.Issues, issue =>
            issue.GameId == fixture.GameId && issue.ModId == fixture.ModId);
        await AssertDeploymentRegistryAsync(paths, fixture);

        var bagRepository = new SqliteBagRepository(paths);
        var bag = Assert.Single(await bagRepository.GetByGameAsync(fixture.GameId));
        Assert.Equal(fixture.BagId, bag.Id);
        Assert.True(bag.IsActive);
        var bagEntry = Assert.Single(bag.Mods);
        Assert.Equal(fixture.ModId, bagEntry.ModId);
        Assert.True(bagEntry.IsActive);
        Assert.Equal(BagModState.Available, bagEntry.State);
        var switchState = await bagRepository.GetSwitchStateAsync(fixture.GameId);
        Assert.Equal(fixture.BagId, switchState!.ActiveBagId);
        Assert.Equal(fixture.SnapshotId, switchState.PreviousSnapshotId);

        var completed = await new SqliteModUpdateTransactionRepository(paths)
            .GetLatestCompletedAsync(fixture.GameId, fixture.ModId);
        Assert.Equal(ModUpdateTransactionState.Recovered, completed!.State);
    }

    private static async Task AssertDeploymentRegistryAsync(
        AppDataPaths paths,
        UpdateCrashFixture fixture)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DestinationPath, Sha256
            FROM DeploymentRegistry
            WHERE GameId = $gameId AND ModId = $modId;
            """;
        command.Parameters.AddWithValue("$gameId", fixture.GameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", fixture.ModId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync();
        var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync())
            actual.Add(reader.GetString(0), reader.GetString(1));
        Assert.Equal(fixture.DeploymentSha256.Count, actual.Count);
        foreach (var (path, hash) in fixture.DeploymentSha256)
            Assert.Equal(hash, actual[path]);
    }

    private static CrashTestProcess StartCrashTestWorker(string root, string mode)
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var projectPath = Path.Combine(repositoryRoot, "Relay.Tests", "Relay.Tests.csproj");
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = repositoryRoot
        };
        startInfo.ArgumentList.Add("test");
        startInfo.ArgumentList.Add(projectPath);
        startInfo.ArgumentList.Add("--no-build");
        startInfo.ArgumentList.Add("--no-restore");
#if DEBUG
        startInfo.ArgumentList.Add("--configuration");
        startInfo.ArgumentList.Add("Debug");
#else
        startInfo.ArgumentList.Add("--configuration");
        startInfo.ArgumentList.Add("Release");
#endif
        startInfo.ArgumentList.Add("--filter");
        startInfo.ArgumentList.Add(
            "FullyQualifiedName~ProcessCrashAfterMutatingAndFirstWithdrawalRecoversInFreshProcess");
        startInfo.ArgumentList.Add("--verbosity");
        startInfo.ArgumentList.Add("normal");
        startInfo.Environment["RELAY_TEST_164_UPDATE_CRASH_MODE"] = mode;
        startInfo.Environment["RELAY_TEST_164_UPDATE_CRASH_ROOT"] = root;
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the isolated update test worker.");
        return new CrashTestProcess(
            process,
            process.StandardOutput.ReadToEndAsync(),
            process.StandardError.ReadToEndAsync());
    }

    private static async Task WaitForFileOrExitAsync(
        Process process,
        string path,
        TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        while (!File.Exists(path) && !process.HasExited && timer.Elapsed < timeout)
            await Task.Delay(TimeSpan.FromMilliseconds(50));
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task StopCrashTestWorkerAsync(CrashTestProcess? worker)
    {
        if (worker is null)
            return;
        if (!worker.Process.HasExited)
        {
            worker.Process.Kill(entireProcessTree: true);
            Assert.True(await WaitForExitAsync(worker.Process, TimeSpan.FromSeconds(30)),
                "The isolated test worker could not be stopped.");
        }
        await Task.WhenAll(worker.Output, worker.Error);
        worker.Process.Dispose();
    }

    private static async Task<string> ReadCrashTestOutputAsync(CrashTestProcess worker)
    {
        var output = await worker.Output;
        var error = await worker.Error;
        return $"stdout: {output}{Environment.NewLine}stderr: {error}";
    }

    private static async Task<UpdateCrashFixture> ReadCrashFixtureAsync(string root) =>
        JsonSerializer.Deserialize<UpdateCrashFixture>(
            await File.ReadAllTextAsync(Path.Combine(root, "fixture.json")))
        ?? throw new InvalidDataException("The update worker did not persist its fixture descriptor.");

    private static async Task<T> ReadWorkerResultAsync<T>(string root, string fileName) =>
        JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(Path.Combine(root, fileName)))
        ?? throw new InvalidDataException($"The update worker did not persist {fileName}.");

    private static async Task<Dictionary<string, string>> GetDirectoryFileHashesAsync(string directory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            result.Add(path, await CalculateFileSha256Async(path));
        return result;
    }

    private static async Task<string> CalculateFileSha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
    }

    private static void AssertPathWithin(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        Assert.StartsWith(
            fullRoot,
            fullPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static async Task WriteSyntheticUpdateArchiveAsync(
        string path,
        string version,
        string payload)
    {
        await using var file = File.Create(path);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        var manifest = archive.CreateEntry("manifest.json");
        await using (var stream = manifest.Open())
        {
            await JsonSerializer.SerializeAsync(stream, new
            {
                name = "SyntheticCommunity-SyntheticMod",
                version_number = version,
                website_url = "https://thunderstore.io/c/synthetic/p/SyntheticCommunity/SyntheticMod/",
                description = "Offline synthetic update process-recovery fixture.",
                dependencies = Array.Empty<string>()
            });
        }
        var packageFile = archive.CreateEntry("mods-unpacked/SyntheticMod/mod.pck");
        await using var packageStream = packageFile.Open();
        await packageStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(payload));
    }

    private static async Task<byte[]> WriteSyntheticGodotZipAsync(string path, string payload)
    {
        await using (var file = File.Create(path))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        await using (var entry = archive.CreateEntry("synthetic-mod.pck").Open())
            await entry.WriteAsync(System.Text.Encoding.UTF8.GetBytes(payload));
        return await File.ReadAllBytesAsync(path);
    }

    [Theory]
    [InlineData("running", "Zamknij grę")]
    [InlineData("safe-scan", "Safe Scan")]
    [InlineData("corrupt-backup", "SHA-256")]
    [InlineData("wrong-identity", "Identyfikatory")]
    [InlineData("busy", "inna operacja")]
    [InlineData("cancelled", null)]
    public async Task RestartedUpdateRecoveryPreservesFilesAndPendingJournalWhenBlocked(
        string scenario, string? expectedDiagnostic)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayRestartedUpdateRecovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Synthetic recovery game", InstallPath = Path.Combine(root, "game") };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archivePath = Path.Combine(paths.ModsDirectory, "fixture", "old.zip");
            Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
            await File.WriteAllTextAsync(archivePath, "user archive content");
            var mod = new Mod { GameId = game.Id, Name = "Synthetic mod", ArchivePath = archivePath, Version = "2.0" };
            await new SqliteModRepository(paths).UpsertAsync(mod);
            var oldMod = mod with { Version = "1.0" };
            var oldSource = new ModConnectSource
            {
                ModId = scenario == "wrong-identity" ? Guid.NewGuid() : mod.Id,
                GameId = game.Id,
                Platform = ConnectPlatform.Unknown,
                Status = ConnectSourceStatus.Unknown
            };
            var backup = Path.Combine(paths.BackupsDirectory, "fixture");
            Directory.CreateDirectory(backup);
            var backupPath = Path.Combine(backup, "previous.archive");
            await File.WriteAllTextAsync(backupPath, "corrupted backup content");
            var destination = Path.Combine(game.InstallPath, "existing.txt");
            await File.WriteAllTextAsync(destination, "user game content");
            var started = DateTimeOffset.UtcNow;
            var transaction = new ModUpdateTransaction
            {
                Id = Guid.NewGuid(), GameId = game.Id, ModId = mod.Id, ModName = mod.Name,
                State = ModUpdateTransactionState.Mutating,
                BackupDirectory = backup,
                OldModJson = JsonSerializer.Serialize(oldMod),
                OldSourceJson = JsonSerializer.Serialize(oldSource),
                OldArchivePath = archivePath,
                OldArchiveSha256 = Convert.ToHexString(SHA256.HashData("original archive"u8)),
                StartedAt = started, UpdatedAt = started
            };
            await new SqliteModUpdateTransactionRepository(paths).SaveAsync(transaction);

            var restartedPaths = new AppDataPaths(root);
            var restartedTransactions = new SqliteModUpdateTransactionRepository(restartedPaths);
            var restartedMods = new SqliteModRepository(restartedPaths);
            var operations = new GameOperationState();
            using var heldOperation = scenario == "busy" ? operations.BeginOperation(game.Id) : null;
            var running = DispatchProxy.Create<IRunningGameDetector, RecoveryGateProxy>();
            ((RecoveryGateProxy)(object)running).Blocked = scenario == "running";
            var safeScan = DispatchProxy.Create<ISafeScanService, RecoveryGateProxy>();
            ((RecoveryGateProxy)(object)safeScan).Blocked = scenario == "safe-scan";
            var service = new ModUpdateApplyService(
                new SqliteGameRepository(restartedPaths), restartedMods, restartedMods,
                UnusedProxy<IConnectService>(), UnusedProxy<IModUpdateDownloadService>(),
                new StubUpdateDetectionService([]), UnusedProxy<IModLibraryService>(),
                new ModWarehouseService(restartedPaths), operations, running, safeScan,
                UnusedProxy<IModDependencyCheckService>(), UnusedProxy<IModConflictCheckService>(),
                updateTransactions: restartedTransactions, appDataPaths: restartedPaths,
                loadOrders: UnusedProxy<IModLoadOrderService>());
            using var cancellation = new CancellationTokenSource();
            if (scenario == "cancelled")
                cancellation.Cancel();

            if (scenario == "cancelled")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => service.RecoverInterruptedUpdatesAsync(cancellation.Token));
            }
            else
            {
                var result = Assert.Single(await service.RecoverInterruptedUpdatesAsync());
                Assert.False(result.RollbackCompleted);
                Assert.Contains(expectedDiagnostic!, result.Description);
            }

            var pending = Assert.Single(await new SqliteModUpdateTransactionRepository(
                new AppDataPaths(root)).GetPendingAsync());
            Assert.Equal(transaction.Id, pending.Id);
            Assert.Equal(scenario is "busy" or "cancelled"
                ? ModUpdateTransactionState.Mutating : ModUpdateTransactionState.RecoveryFailed, pending.State);
            if (scenario is not ("busy" or "cancelled"))
                Assert.Contains(expectedDiagnostic!, pending.ErrorMessage);
            Assert.Equal("user archive content", await File.ReadAllTextAsync(archivePath));
            Assert.Equal("user game content", await File.ReadAllTextAsync(destination));
            Assert.Equal("corrupted backup content", await File.ReadAllTextAsync(backupPath));
            Assert.Equal("2.0", Assert.Single(await restartedMods.GetByGameAsync(game.Id)).Version);
            Assert.Null(await restartedTransactions.GetLatestCompletedAsync(game.Id, mod.Id));
            Assert.Equal(scenario == "busy", operations.IsOperationInProgress(game.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("unique")]
    [InlineData("different")]
    [InlineData("identical")]
    [InlineData("missing-deployment")]
    public async Task StagedGodotPckPathRemainsUnknownWhenDeploymentMayRename(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedGodotPck", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Fixture",
                InstallPath = Path.Combine(root, "game"),
                EngineName = "Godot Engine"
            };
            Directory.CreateDirectory(Path.Combine(game.InstallPath, "mods-unpacked"));
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var mods = new SqliteModRepository(paths);
            var library = new ModLibraryService(paths, gameRepository: games, modRepository: mods);
            var old = await CreatePckModAsync(paths, game, "old", "previous.pck", "previous");
            var other = await CreatePckModAsync(paths, game, "other", "shared.pck", "other");
            await mods.UpsertAsync(old);
            await mods.UpsertAsync(other);
            var oldInstall = await library.InstallAsync(old, game.InstallPath);
            var otherInstall = await library.InstallAsync(other, game.InstallPath);
            Assert.Equal("AKTYWNY", oldInstall.Status);
            Assert.Equal("AKTYWNY", otherInstall.Status);
            var otherDestination = Assert.Single(otherInstall.DeploymentFiles).DestinationPath;
            Assert.Equal(Path.Combine(game.InstallPath, "mods-unpacked", "shared.pck"), otherDestination);
            if (scenario == "missing-deployment")
                File.Delete(otherDestination);
            var stagedDirectory = Path.Combine(paths.ModsDirectory, "staged");
            var stagedWork = Path.Combine(stagedDirectory, "_work");
            Directory.CreateDirectory(stagedWork);
            var stagedFileName = scenario == "unique" ? "unique.pck" : "shared.pck";
            var stagedArchive = Path.Combine(stagedDirectory, stagedFileName);
            var stagedContent = scenario == "identical" ? "other" : "new";
            await File.WriteAllTextAsync(stagedArchive, stagedContent);
            var updated = old with { ArchivePath = stagedArchive };
            var before = await ReadConflictTablesAsync(paths);

            var result = await StagedFileConflictCheck.EvaluateAsync(
                paths, game, old, updated, stagedWork, [old, other], CancellationToken.None);

            Assert.Empty(result.Conflicts);
            Assert.NotEmpty(result.Warnings);
            Assert.Equal(before, await ReadConflictTablesAsync(paths));
            if (scenario != "missing-deployment")
            {
                var installed = await library.InstallAsync(updated, game.InstallPath);
                Assert.Equal("AKTYWNY", installed.Status);
                var actual = Assert.Single(installed.DeploymentFiles).DestinationPath;
                Assert.NotEqual(otherDestination, actual);
                if (scenario == "unique")
                    Assert.Equal(Path.Combine(game.InstallPath, "mods-unpacked", "unique.pck"), actual);
                else
                    Assert.StartsWith("shared-", Path.GetFileName(actual), StringComparison.OrdinalIgnoreCase);
                Assert.Equal("other", await File.ReadAllTextAsync(otherDestination));
                Assert.Equal(stagedContent, await File.ReadAllTextAsync(actual));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<Mod> CreatePckModAsync(
        AppDataPaths paths, Game game, string name, string fileName, string content)
    {
        var directory = Path.Combine(paths.ModsDirectory, name);
        var work = Path.Combine(directory, "_work");
        Directory.CreateDirectory(work);
        var archive = Path.Combine(directory, fileName);
        await File.WriteAllTextAsync(archive, content);
        var mod = new Mod
        {
            GameId = game.Id,
            Name = name,
            ArchivePath = archive,
            Format = "PCK",
            ModType = "Pakiet Godot PCK",
            Status = "AKTYWNY"
        };
        return mod with { Identity = await ModIdentityAnalyzer.AnalyzeAsync(game, mod.Id, archive, work) };
    }

    [Theory]
    [InlineData("different", true, false)]
    [InlineData("identical", false, false)]
    [InlineData("missing-deployment", false, true)]
    [InlineData("nested-archive", false, true)]
    [InlineData("duplicate-name", false, true)]
    public async Task StagedUnrealCheckUsesVerifiedActualDeploymentPaths(
        string scenario, bool expectedConflict, bool expectedWarning)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedUnrealFiles", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Fixture",
                InstallPath = Path.Combine(root, "game"),
                EngineName = "Unreal Engine 4"
            };
            Directory.CreateDirectory(Path.Combine(game.InstallPath, "Content", "Paks", "~mods"));
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var mods = new SqliteModRepository(paths);
            var library = new ModLibraryService(paths, gameRepository: games, modRepository: mods);
            var old = await CreateUnrealFileModAsync(paths, game, "old", "old.pak", "old");
            var other = await CreateUnrealFileModAsync(paths, game, "other", "shared.pak", "other");
            await mods.UpsertAsync(old);
            await mods.UpsertAsync(other);
            var oldInstall = await library.InstallAsync(old, game.InstallPath);
            var otherInstall = await library.InstallAsync(other, game.InstallPath);
            Assert.Equal("AKTYWNY", oldInstall.Status);
            Assert.Equal("AKTYWNY", otherInstall.Status);
            var otherDestination = Assert.Single(otherInstall.DeploymentFiles).DestinationPath;
            Assert.Equal(Path.Combine(game.InstallPath, "Content", "Paks", "~mods", "shared.pak"), otherDestination);
            if (scenario == "missing-deployment")
                File.Delete(otherDestination);
            var staged = Path.Combine(paths.ModsDirectory, "staged");
            Directory.CreateDirectory(staged);
            var stagedFile = Path.Combine(staged, "shared.pak");
            await File.WriteAllTextAsync(stagedFile, scenario == "identical" ? "other" : "new");
            if (scenario == "nested-archive")
                using (ZipFile.Open(Path.Combine(staged, "nested.zip"), ZipArchiveMode.Create)) { }
            if (scenario == "duplicate-name")
            {
                var duplicateDirectory = Path.Combine(staged, "nested");
                Directory.CreateDirectory(duplicateDirectory);
                await File.WriteAllTextAsync(Path.Combine(duplicateDirectory, "shared.pak"), "new");
            }
            var before = await ReadConflictTablesAsync(paths);

            var result = await StagedFileConflictCheck.EvaluateAsync(
                paths, game, old, old, staged, [old, other], CancellationToken.None);

            Assert.Equal(expectedConflict, result.ForActiveMods(old.Id, [old, other], new HashSet<Guid>()).Count == 1);
            Assert.Equal(expectedWarning, result.Warnings.Count > 0);
            Assert.Equal(before, await ReadConflictTablesAsync(paths));
            Assert.Equal(scenario == "identical" ? "other" : "new", await File.ReadAllTextAsync(stagedFile));
            if (scenario == "different")
            {
                var inactive = old with { Status = "WYŁĄCZONY" };
                var hypothetical = await StagedFileConflictCheck.EvaluateAsync(
                    paths, game, inactive, inactive, staged, [inactive, other], CancellationToken.None);
                Assert.Empty(hypothetical.Conflicts);
                Assert.Contains(hypothetical.Warnings, warning => warning.Contains("przyszłej ścieżki", StringComparison.Ordinal));
            }
            if (scenario == "identical")
            {
                await StagedFileConflictCheck.RevalidateDeploymentsAsync(
                    paths, game, [old, other], result, CancellationToken.None);
                var originalTarget = Path.GetDirectoryName(otherDestination)!;
                Directory.Move(originalTarget, Path.Combine(game.InstallPath, "moved-mods"));
                Directory.CreateDirectory(Path.Combine(game.InstallPath, "Alternative", "Content", "Paks", "~mods"));
                Assert.Throws<InvalidOperationException>(() =>
                    StagedFileConflictCheck.RevalidateUnrealTarget(game, result));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<Mod> CreateUnrealFileModAsync(
        AppDataPaths paths, Game game, string name, string fileName, string content)
    {
        var directory = Path.Combine(paths.ModsDirectory, name);
        var work = Path.Combine(directory, "_work");
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, fileName), content);
        var archive = Path.Combine(directory, "mod.zip");
        using (ZipFile.Open(archive, ZipArchiveMode.Create)) { }
        var mod = new Mod
        {
            GameId = game.Id,
            Name = name,
            ArchivePath = archive,
            Format = "ZIP",
            ModType = "Unreal Mod",
            Status = "AKTYWNY"
        };
        return mod with { Identity = await ModIdentityAnalyzer.AnalyzeAsync(game, mod.Id, archive, work) };
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("modified", false)]
    [InlineData("new-empty-directory", false)]
    [InlineData("missing", false)]
    public async Task CompletedUpdateCleansOnlyUnchangedPreviousWork(string scenario, bool shouldDelete)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayUpdateCleanupTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "previous-work");
        Directory.CreateDirectory(work);
        try
        {
            var file = Path.Combine(work, "old.txt");
            await File.WriteAllTextAsync(file, "previous content");
            var fingerprintMethod = typeof(ModUpdateApplyService).GetMethod(
                "CalculateWorkFingerprintAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var fingerprint = await Assert.IsAssignableFrom<Task<string>>(
                fingerprintMethod.Invoke(null, [work, CancellationToken.None]));
            if (scenario == "modified")
                await File.WriteAllTextAsync(file, "changed content");
            else if (scenario == "new-empty-directory")
                Directory.CreateDirectory(Path.Combine(work, "new-directory"));
            else if (scenario == "missing")
                Directory.Move(work, Path.Combine(root, "moved-work"));

            var cleanupMethod = typeof(ModUpdateApplyService).GetMethod(
                "CleanupPreviousWorkAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var warning = await Assert.IsAssignableFrom<Task<string?>>(
                cleanupMethod.Invoke(null, [root, work, fingerprint]));

            Assert.Equal(shouldDelete, warning is null);
            if (shouldDelete)
                Assert.False(Directory.Exists(work));
            else
                Assert.Contains("Nie ukończono sprzątania", warning, StringComparison.Ordinal);
            if (scenario is "modified" or "new-empty-directory")
                Assert.True(Directory.Exists(work));
            if (scenario == "modified")
                Assert.Equal("changed content", await File.ReadAllTextAsync(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("complete", true)]
    [InlineData("case", true)]
    [InlineData("missing", false)]
    [InlineData("different-directory", false)]
    [InlineData("duplicate-utoc", false)]
    [InlineData("duplicate-ucas", false)]
    [InlineData("short-ucas", false)]
    [InlineData("oversized-ucas", false)]
    [InlineData("too-many-entries", false)]
    public async Task StagedNestedIoStoreUsesOnlyUniqueBoundedPairs(string scenario, bool expectedWarning)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedIoTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Unreal" };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var oldArchive = CreateResourceArchive(root, "old.zip", "Content/shared.uasset", "old");
            var otherArchive = CreateResourceArchive(root, "other.zip", "Content/shared.uasset", "other");
            var stagedArchive = CreateIoStoreArchive(root, scenario);
            var old = CreateResourceMod(game.Id, "Unreal", "Unreal Mod", "old", oldArchive);
            var other = CreateResourceMod(game.Id, "Unreal", "Unreal Mod", "other", otherArchive);
            await repository.UpsertAsync(old);
            await repository.UpsertAsync(other);
            var current = await repository.GetByGameAsync(game.Id);
            await new ModConflictService(paths).RefreshAsync(game.Id);
            var before = await ReadConflictTablesAsync(paths);

            var edges = await StagedResourceConflictCheck.EvaluateAsync(
                paths, game, current, old with { ArchivePath = stagedArchive }, CancellationToken.None);

            var warnings = StagedResourceConflictCheck.WarningsForActiveMods(old.Id, current, edges);
            Assert.Equal(expectedWarning, warnings.Count > 0);
            if (expectedWarning)
            {
                Assert.Contains(edges, edge => edge.State == ModConflictState.Unknown
                    && edge.ProblemPaths.Contains("/Game/Content/shared.uasset")
                    && edge.ModIds.Contains(old.Id) && edge.ModIds.Contains(other.Id));
            }
            else
            {
                await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
                await connection.OpenAsync();
                await using var transaction = connection.BeginTransaction();
                await SqliteModConflictStore.PreviewStagedResourcesAsync(
                    connection, transaction, game.Id, current,
                    old with { ArchivePath = stagedArchive }, CancellationToken.None);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT AnalysisStatus FROM ModUnrealResourceIndex
                    WHERE GameId = $game AND ModId = $mod AND ResourcePath = 'io://nested/test.utoc';
                    """;
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                command.Parameters.AddWithValue("$mod", old.Id.ToString("D"));
                Assert.Equal("Unknown", await command.ExecuteScalarAsync());
                await transaction.RollbackAsync();
            }
            Assert.Equal(before, await ReadConflictTablesAsync(paths));
            Assert.Empty(Directory.GetFileSystemEntries(game.InstallPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateIoStoreArchive(string root, string scenario)
    {
        var path = Path.Combine(root, "staged.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var header = new byte[128];
        "/Game/Content/shared.uasset"u8.CopyTo(header);
        using (var stream = archive.CreateEntry("nested/test.utoc").Open())
            stream.Write(header);
        if (scenario == "duplicate-utoc")
        {
            using var stream = archive.CreateEntry("nested/TEST.UTOC").Open();
            stream.Write(header);
        }
        if (scenario != "missing")
        {
            var name = scenario switch
            {
                "case" => "nested/TEST.UCAS",
                "different-directory" => "other/test.ucas",
                _ => "nested/test.ucas"
            };
            using var stream = archive.CreateEntry(name).Open();
            if (scenario == "oversized-ucas")
            {
                var buffer = new byte[64 * 1024];
                for (var index = 0; index < 512; index++)
                    stream.Write(buffer);
                stream.WriteByte(0);
            }
            else
            {
                stream.Write(new byte[scenario == "short-ucas" ? 63 : 128]);
            }
        }
        if (scenario == "duplicate-ucas")
        {
            using var stream = archive.CreateEntry("nested/TEST.UCAS").Open();
            stream.Write(new byte[128]);
        }
        if (scenario == "too-many-entries")
        {
            for (var index = 0; index < 4999; index++)
                archive.CreateEntry($"unrelated/{index}.txt");
        }
        return path;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StagedNestedPakPathsRemainUncertainAndAreNotPersisted(
        bool otherNested, bool duplicatePath)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedPakTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Unreal" };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var oldArchive = CreateResourceArchive(root, "old.zip", "Content/shared.uasset", "same");
            var otherArchive = otherNested
                ? CreatePakArchive(root, "other.zip", false)
                : CreateResourceArchive(root, "other.zip", "Content/shared.uasset", "same");
            var stagedArchive = CreatePakArchive(root, "staged.zip", duplicatePath);
            var old = CreateResourceMod(game.Id, "Unreal", "Unreal Mod", "old", oldArchive);
            var other = CreateResourceMod(game.Id, "Unreal", "Unreal Mod", "other", otherArchive);
            await repository.UpsertAsync(old);
            await repository.UpsertAsync(other);
            var current = await repository.GetByGameAsync(game.Id);
            await new ModConflictService(paths).RefreshAsync(game.Id);
            var before = await ReadConflictTablesAsync(paths);

            var edges = await StagedResourceConflictCheck.EvaluateAsync(
                paths, game, current, old with { ArchivePath = stagedArchive }, CancellationToken.None);

            Assert.Contains(edges, edge => edge.State == ModConflictState.Unknown
                && edge.ProblemPaths.Contains("/Game/Content/shared.uasset")
                && edge.ModIds.Contains(old.Id) && edge.ModIds.Contains(other.Id));
            Assert.NotEmpty(StagedResourceConflictCheck.WarningsForActiveMods(old.Id, current, edges));
            Assert.Equal(before, await ReadConflictTablesAsync(paths));
            Assert.Empty(Directory.GetFileSystemEntries(game.InstallPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreatePakArchive(string root, string name, bool duplicatePath)
    {
        var path = Path.Combine(root, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        if (duplicatePath)
        {
            using var writer = new StreamWriter(archive.CreateEntry("Content/shared.uasset").Open());
            writer.Write("same");
        }
        using var stream = archive.CreateEntry("nested/test.pak").Open();
        var index = "/Game/Content/shared.uasset\0"u8.ToArray();
        stream.Write(index);
        var footer = new byte[44];
        BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(0, 4), 0x5A6F12E1);
        BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(4, 4), 11);
        BinaryPrimitives.WriteUInt64LittleEndian(footer.AsSpan(16, 8), (ulong)index.Length);
        stream.Write(footer);
        return path;
    }

    [Fact]
    public async Task CorruptStagedNestedPakRemainsUnknown()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedPakTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Unreal" };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var oldArchive = CreateResourceArchive(root, "old.zip", "old.uasset", "old");
            var stagedArchive = CreateResourceArchive(root, "corrupt.zip", "nested/test.pak", "not a valid pak");
            var old = CreateResourceMod(game.Id, "Unreal", "Unreal Mod", "old", oldArchive);
            await repository.UpsertAsync(old);
            var current = await repository.GetByGameAsync(game.Id);
            var before = await ReadConflictTablesAsync(paths);

            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var transaction = connection.BeginTransaction();
                await SqliteModConflictStore.PreviewStagedResourcesAsync(
                    connection, transaction, game.Id, current,
                    old with { ArchivePath = stagedArchive }, CancellationToken.None);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT AnalysisStatus FROM ModUnrealResourceIndex
                    WHERE GameId = $game AND ModId = $mod AND ResourcePath = 'io://pak';
                    """;
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                command.Parameters.AddWithValue("$mod", old.Id.ToString("D"));
                Assert.Equal("Unknown", await command.ExecuteScalarAsync());
                await transaction.RollbackAsync();
            }

            Assert.Equal(before, await ReadConflictTablesAsync(paths));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(3, false, true)]
    [InlineData(4, false, true)]
    [InlineData(4, true, true)]
    [InlineData(4, false, false)]
    public async Task StagedNestedPckResourcesArePreviewedWithoutPersisting(
        int major, bool duplicateResource, bool differentResource)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedPckTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Godot" };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var oldArchive = CreateResourceArchive(root, "old.zip", "content/shared.tres", "same");
            var otherArchive = CreateResourceArchive(root, "other.zip", "content/shared.tres", "same");
            var stagedArchive = Path.Combine(root, "staged.zip");
            using (var archive = ZipFile.Open(stagedArchive, ZipArchiveMode.Create))
            {
                using (var stream = archive.CreateEntry("nested/first.pck").Open())
                    await stream.WriteAsync(CreatePckBytes(
                        major, duplicateResource || !differentResource ? "same" : "different"));
                if (duplicateResource)
                {
                    using var stream = archive.CreateEntry("nested/second.pck").Open();
                    await stream.WriteAsync(CreatePckBytes(major, "different"));
                }
            }
            var old = CreateResourceMod(game.Id, "Godot", "Godot Mod", "old", oldArchive);
            var other = CreateResourceMod(game.Id, "Godot", "Godot Mod", "other", otherArchive);
            await repository.UpsertAsync(old);
            await repository.UpsertAsync(other);
            var current = await repository.GetByGameAsync(game.Id);
            await new ModConflictService(paths).RefreshAsync(game.Id);
            var before = await ReadConflictTablesAsync(paths);

            var edges = await StagedResourceConflictCheck.EvaluateAsync(
                paths, game, current, old with { ArchivePath = stagedArchive }, CancellationToken.None);

            if (differentResource)
            {
                Assert.Contains(edges, edge => edge.State == ModConflictState.Unknown
                    && edge.ProblemPaths.Contains("res://content/shared.tres")
                    && edge.ModIds.Contains(old.Id) && edge.ModIds.Contains(other.Id));
                Assert.NotEmpty(StagedResourceConflictCheck.WarningsForActiveMods(old.Id, current, edges));
            }
            else
            {
                Assert.Empty(StagedResourceConflictCheck.WarningsForActiveMods(old.Id, current, edges));
            }
            Assert.Equal(before, await ReadConflictTablesAsync(paths));
            Assert.Empty(Directory.GetFileSystemEntries(game.InstallPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OversizedStagedNestedPckRemainsUnknown()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedPckTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Godot" };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var oldArchive = CreateResourceArchive(root, "old.zip", "old.tres", "old");
            var stagedArchive = Path.Combine(root, "large.zip");
            using (var archive = ZipFile.Open(stagedArchive, ZipArchiveMode.Create))
            using (var stream = archive.CreateEntry("nested/large.pck").Open())
            {
                var buffer = new byte[64 * 1024];
                for (var index = 0; index < 256; index++)
                    await stream.WriteAsync(buffer);
                stream.WriteByte(0);
            }
            var old = CreateResourceMod(game.Id, "Godot", "Godot Mod", "old", oldArchive);
            await repository.UpsertAsync(old);
            var current = await repository.GetByGameAsync(game.Id);
            var before = await ReadConflictTablesAsync(paths);

            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var transaction = connection.BeginTransaction();
                await SqliteModConflictStore.PreviewStagedResourcesAsync(
                    connection, transaction, game.Id, current,
                    old with { ArchivePath = stagedArchive }, CancellationToken.None);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT AnalysisStatus FROM ModGodotResourceIndex
                    WHERE GameId = $game AND ModId = $mod AND ResourcePath = 'pck://nested/large.pck';
                    """;
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                command.Parameters.AddWithValue("$mod", old.Id.ToString("D"));
                Assert.Equal("Unknown", await command.ExecuteScalarAsync());
                await transaction.RollbackAsync();
            }

            Assert.Equal(before, await ReadConflictTablesAsync(paths));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] CreatePckBytes(int major, string content)
    {
        var path = "res://content/shared.tres"u8.ToArray();
        var contentBytes = System.Text.Encoding.UTF8.GetBytes(content);
        using var stream = new MemoryStream();
        stream.Write("GDPC"u8);
        var header = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)major);
        stream.Write(header);
        var count = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(count, 1);
        stream.Write(count);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)path.Length);
        stream.Write(length);
        stream.Write(path);
        var entry = new byte[36];
        BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0, 8), (ulong)(32 + 4 + 4 + path.Length + entry.Length));
        BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(8, 8), (ulong)contentBytes.Length);
        stream.Write(entry);
        stream.Write(contentBytes);
        return stream.ToArray();
    }

    [Theory]
    [InlineData("Godot", "Godot Mod", "shared.tres", "GodotPckOrArchive", "ModGodotResourceIndex", true)]
    [InlineData("Unreal", "Unreal Mod", "Content/shared.uasset", "UnrealPackageOrArchive", "ModUnrealResourceIndex", false)]
    [InlineData("Unity", "BepInEx Mod", "shared.assetbundle", "UnityAssetIndex", "ModUnityAssetIndex", true)]
    public async Task StagedResourcesWarnWithoutPersistingIndexesOrEdges(
        string engine, string modType, string resource, string source, string resourceTable, bool otherActive)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedResourceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = engine };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var oldArchive = CreateResourceArchive(root, "old.zip", resource, "other");
            var otherArchive = CreateResourceArchive(root, "other.zip", resource, "other");
            var stagedArchive = CreateResourceArchive(root, "staged.zip", resource, "new");
            var sharedArchive = CreateResourceArchive(root, "shared.zip", resource, "other");
            var old = CreateResourceMod(game.Id, engine, modType, "old", oldArchive);
            var other = CreateResourceMod(game.Id, engine, modType, "other", otherArchive) with
            {
                Status = otherActive ? "AKTYWNY" : "WYŁĄCZONY"
            };
            await repository.UpsertAsync(old);
            await repository.UpsertAsync(other);
            var current = await repository.GetByGameAsync(game.Id);
            var conflicts = new ModConflictService(paths);
            await conflicts.RefreshAsync(game.Id);
            var before = await ReadConflictTablesAsync(paths);
            var stagedHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(stagedArchive)));

            var edges = await StagedResourceConflictCheck.EvaluateAsync(
                paths, game, current, old with { ArchivePath = stagedArchive }, CancellationToken.None);

            Assert.Contains(edges, edge => edge.Source == source
                && edge.State == ModConflictState.Unknown
                && edge.Confidence == ModConflictConfidence.Low
                && edge.ModIds.Contains(old.Id) && edge.ModIds.Contains(other.Id));
            var activeBag = current.Select(mod => mod.Id == other.Id
                ? mod with { Status = "AKTYWNY" } : mod).ToArray();
            Assert.NotEmpty(StagedResourceConflictCheck.WarningsForActiveMods(old.Id, activeBag, edges));
            Assert.Equal(otherActive, StagedResourceConflictCheck.WarningsForActiveMods(old.Id, current, edges).Count > 0);
            Assert.Empty(StagedResourceConflictCheck.WarningsForActiveMods(
                old.Id, current.Select(mod => mod.Id == other.Id
                    ? mod with { Status = "WYŁĄCZONY" } : mod).ToArray(), edges));
            Assert.Empty(StagedResourceConflictCheck.WarningsForActiveMods(
                old.Id, activeBag.Select(mod => mod.Id == old.Id
                    ? mod with { Status = "WYŁĄCZONY" } : mod).ToArray(), edges));
            var sharedEdges = await StagedResourceConflictCheck.EvaluateAsync(
                paths, game, current, old with { ArchivePath = sharedArchive }, CancellationToken.None);
            Assert.Empty(StagedResourceConflictCheck.WarningsForActiveMods(old.Id, activeBag, sharedEdges));
            Assert.Equal(before, await ReadConflictTablesAsync(paths));
            Assert.Equal(stagedHash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(stagedArchive))));
            Assert.Empty(Directory.GetFileSystemEntries(game.InstallPath));
            await Assert.ThrowsAsync<InvalidOperationException>(() => StagedResourceConflictCheck.EvaluateAsync(
                paths, game, current.Where(mod => mod.Id == old.Id).ToArray(),
                old with { ArchivePath = stagedArchive }, CancellationToken.None));
            Assert.Equal(before, await ReadConflictTablesAsync(paths));

            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = $"""
                    CREATE TRIGGER FailStagedResource BEFORE INSERT ON {resourceTable}
                    BEGIN SELECT RAISE(ABORT, 'fixture staged resource failure'); END;
                    """;
                await command.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAsync<SqliteException>(() => StagedResourceConflictCheck.EvaluateAsync(
                paths, game, current, old with { ArchivePath = stagedArchive }, CancellationToken.None));
            Assert.Equal(before, await ReadConflictTablesAsync(paths));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateResourceArchive(string root, string name, string resource, string content)
    {
        var archivePath = Path.Combine(root, name);
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(resource).Open());
        writer.Write(content);
        return archivePath;
    }

    private static Mod CreateResourceMod(Guid gameId, string engine, string modType, string name, string archive)
    {
        var mod = new Mod
        {
            GameId = gameId, Name = name, ArchivePath = archive,
            Format = "ZIP", ModType = modType, Status = "AKTYWNY"
        };
        return mod with
        {
            Identity = new ModIdentity
            {
                RelayModId = mod.Id, GameId = gameId, Name = name, Engine = engine,
                ContentSha256 = new string('a', 64), ArchiveSha256 = new string('b', 64),
                WorkContentSignature = "fixture", AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow
            }
        };
    }

    private static async Task<string> ReadConflictTablesAsync(AppDataPaths paths)
    {
        var tables = new[]
        {
            "ModFileIndex", "ModConflictEdges", "ModConflictMembers",
            "ModGodotResourceIndex", "ModGodotScriptIndex", "ModUnrealResourceIndex",
            "ModUnityAssemblyIndex", "ModUnityHarmonyIndex", "ModUnityAssetIndex"
        };
        var rows = new List<string>();
        await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
        await connection.OpenAsync();
        foreach (var table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} ORDER BY rowid;";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(table + ":" + JsonSerializer.Serialize(values));
            }
        }
        return JsonSerializer.Serialize(rows);
    }

    [Theory]
    [InlineData("BepInEx", "old.cfg", "old", "new", true)]
    [InlineData("BepInEx", "shared.cfg", "other", "new", true)]
    [InlineData("BepInEx", "shared.cfg", "old", "new", false)]
    [InlineData("BepInEx", "old.cfg", "old", "other", false)]
    [InlineData("MelonLoader", "old.cfg", "old", "new", true)]
    [InlineData("MelonLoader", "shared.cfg", "other", "new", true)]
    [InlineData("MelonLoader", "shared.cfg", "old", "new", false)]
    [InlineData("MelonLoader", "old.cfg", "old", "other", false)]
    public async Task StagedUnityCheckDistinguishesNewExistingAndSharedFiles(
        string loader, string previousName, string previousContent, string stagedContent, bool expectedConflict)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedUnityTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            var game = new Game
            {
                Name = "Fixture",
                InstallPath = Path.Combine(root, "game"),
                EngineName = "Unity"
            };
            Directory.CreateDirectory(game.InstallPath);
            var old = (await CreateUnityModAsync(paths, game, "old", previousName, previousContent, loader))
                with { Status = "WYŁĄCZONY" };
            var other = (await CreateUnityModAsync(paths, game, "other", "shared.cfg", "other", loader))
                with { Status = "WYŁĄCZONY" };
            var staged = Path.Combine(paths.ModsDirectory, "staged");
            var stagedFile = loader == "BepInEx"
                ? Path.Combine(staged, "BepInEx", "config", "shared.cfg")
                : Path.Combine(staged, "MelonLoader", "Mods", "shared.cfg");
            Directory.CreateDirectory(Path.GetDirectoryName(stagedFile)!);
            await File.WriteAllTextAsync(stagedFile, stagedContent);

            var result = await StagedFileConflictCheck.EvaluateAsync(
                paths, game, old, old, staged, [old, other], CancellationToken.None);

            Assert.Empty(result.Warnings);
            Assert.Equal(expectedConflict ? 1 : 0, result.Conflicts.Count);
            var activeOld = old with { Status = "AKTYWNY" };
            var activeOther = other with { Status = "AKTYWNY" };
            Assert.Equal(expectedConflict ? 1 : 0, result.ForActiveMods(old.Id, [activeOld, activeOther], new HashSet<Guid>()).Count);
            Assert.Empty(result.ForActiveMods(old.Id, [activeOld, other], new HashSet<Guid>()));
            Assert.Empty(result.ForActiveMods(old.Id, [old, activeOther], new HashSet<Guid>()));
            Assert.Empty(result.ForActiveMods(old.Id, [activeOld, activeOther], new HashSet<Guid> { other.Id }));
            Assert.Equal(stagedContent, await File.ReadAllTextAsync(stagedFile));
            Assert.Empty(Directory.GetFileSystemEntries(game.InstallPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("mixed-loaders")]
    [InlineData("duplicate-roots")]
    [InlineData("unanchored-dll")]
    public async Task StagedUnityCheckReportsAmbiguousLayouts(string layout)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedUnityTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Unity" };
            Directory.CreateDirectory(game.InstallPath);
            var old = (await CreateUnityModAsync(paths, game, "old", "old.cfg", "old")) with { Status = "WYŁĄCZONY" };
            var other = (await CreateUnityModAsync(paths, game, "other", "shared.cfg", "other")) with { Status = "WYŁĄCZONY" };
            var staged = Path.Combine(paths.ModsDirectory, "staged");
            var baseFile = Path.Combine(staged, "BepInEx", "config", "shared.cfg");
            Directory.CreateDirectory(Path.GetDirectoryName(baseFile)!);
            await File.WriteAllTextAsync(baseFile, "new");
            var extra = layout switch
            {
                "mixed-loaders" => Path.Combine(staged, "MelonLoader", "Mods", "other.cfg"),
                "duplicate-roots" => Path.Combine(staged, "nested", "BepInEx", "config", "shared.cfg"),
                _ => Path.Combine(staged, "plugin.dll")
            };
            Directory.CreateDirectory(Path.GetDirectoryName(extra)!);
            await File.WriteAllTextAsync(extra, "fixture");

            var result = await StagedFileConflictCheck.EvaluateAsync(
                paths, game, old, old, staged, [old, other], CancellationToken.None);

            Assert.Empty(result.Conflicts);
            Assert.NotEmpty(result.Warnings);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StagedUnityCheckReportsUnverifiedContentWithoutConfirmingConflict()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedUnityTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Unity" };
            Directory.CreateDirectory(game.InstallPath);
            var old = (await CreateUnityModAsync(paths, game, "old", "old.cfg", "old")) with { Status = "WYŁĄCZONY" };
            var other = (await CreateUnityModAsync(paths, game, "other", "shared.cfg", "other")) with { Status = "WYŁĄCZONY" };
            var otherFile = Path.Combine(
                ModLibraryService.GetWorkDirectory(other.ArchivePath!, false), "BepInEx", "config", "shared.cfg");
            var previousTime = File.GetLastWriteTimeUtc(otherFile);
            await File.WriteAllTextAsync(otherFile, "stale");
            File.SetLastWriteTimeUtc(otherFile, previousTime);
            var staged = Path.Combine(paths.ModsDirectory, "staged");
            var stagedFile = Path.Combine(staged, "BepInEx", "config", "shared.cfg");
            Directory.CreateDirectory(Path.GetDirectoryName(stagedFile)!);
            await File.WriteAllTextAsync(stagedFile, "new");

            var result = await StagedFileConflictCheck.EvaluateAsync(
                paths, game, old, old, staged, [old, other], CancellationToken.None);

            Assert.Empty(result.Conflicts);
            Assert.Contains(result.Warnings, warning => warning.Contains("other", StringComparison.Ordinal));
            Assert.DoesNotContain(other.Id, result.VerifiedModIds);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("old.cfg", "other-location.cfg", false)]
    [InlineData("old.cfg", "shared.cfg", true)]
    [InlineData("shared.cfg", "shared.cfg", true)]
    public async Task StagedUnityCheckUsesActualActiveDeploymentPaths(
        string previousName, string otherDestination, bool expectedConflict)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedUnityTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Unity" };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var old = await CreateUnityModAsync(paths, game, "old", previousName, "old");
            var other = await CreateUnityModAsync(paths, game, "other", "shared.cfg", "other");
            var mods = new SqliteModRepository(paths);
            await mods.UpsertAsync(old);
            await mods.UpsertAsync(other);
            await InsertActiveUnityDeploymentAsync(paths, game, old, previousName, "old-location.cfg");
            await InsertActiveUnityDeploymentAsync(paths, game, other, "shared.cfg", otherDestination);
            var staged = Path.Combine(paths.ModsDirectory, "staged");
            var stagedFile = Path.Combine(staged, "BepInEx", "config", "shared.cfg");
            Directory.CreateDirectory(Path.GetDirectoryName(stagedFile)!);
            await File.WriteAllTextAsync(stagedFile, "new");

            var result = await StagedFileConflictCheck.EvaluateAsync(
                paths, game, old, old, staged, [old, other], CancellationToken.None);

            Assert.Empty(result.Warnings);
            Assert.Equal(expectedConflict ? 1 : 0, result.ForActiveMods(
                old.Id, [old, other], new HashSet<Guid>()).Count);
            await StagedFileConflictCheck.RevalidateDeploymentsAsync(
                paths, game, [old, other], result, CancellationToken.None);
            if (otherDestination == "other-location.cfg")
            {
                await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE DeploymentRegistry SET Method = 'SHARED' WHERE ModId = $mod;";
                command.Parameters.AddWithValue("$mod", other.Id.ToString("D"));
                await command.ExecuteNonQueryAsync();
            }
            else
            {
                var destination = Path.Combine(game.InstallPath, "BepInEx", "config", otherDestination);
                var timestamp = File.GetLastWriteTimeUtc(destination);
                await File.WriteAllTextAsync(destination, "stale");
                File.SetLastWriteTimeUtc(destination, timestamp);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                StagedFileConflictCheck.RevalidateDeploymentsAsync(
                    paths, game, [old, other], result, CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedUnityCheckRequiresCompleteActiveDeploymentRegistry(bool complete)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedUnityTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Unity" };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var old = await CreateUnityModAsync(paths, game, "old", "old.cfg", "old");
            var other = await CreateUnityModAsync(paths, game, "other", "other.cfg", "other");
            var otherWork = ModLibraryService.GetWorkDirectory(other.ArchivePath!, false);
            var shared = Path.Combine(otherWork, "BepInEx", "config", "shared.cfg");
            await File.WriteAllTextAsync(shared, "other");
            other = other with
            {
                Identity = await ModIdentityAnalyzer.AnalyzeAsync(game, other.Id, other.ArchivePath!, otherWork)
            };
            var mods = new SqliteModRepository(paths);
            await mods.UpsertAsync(old);
            await mods.UpsertAsync(other);
            await InsertActiveUnityDeploymentAsync(paths, game, old, "old.cfg", "old.cfg");
            await InsertActiveUnityDeploymentAsync(paths, game, other, "other.cfg", "other.cfg");
            if (complete)
                await InsertActiveUnityDeploymentAsync(paths, game, other, "shared.cfg", "shared.cfg");
            var staged = Path.Combine(paths.ModsDirectory, "staged");
            var stagedFile = Path.Combine(staged, "BepInEx", "config", "shared.cfg");
            Directory.CreateDirectory(Path.GetDirectoryName(stagedFile)!);
            await File.WriteAllTextAsync(stagedFile, "new");

            var result = await StagedFileConflictCheck.EvaluateAsync(
                paths, game, old, old, staged, [old, other], CancellationToken.None);

            Assert.Equal(complete, result.ForActiveMods(old.Id, [old, other], new HashSet<Guid>()).Count == 1);
            Assert.Equal(!complete, result.Warnings.Any(warning => warning.Contains("other", StringComparison.Ordinal)));
            if (complete)
            {
                await StagedFileConflictCheck.RevalidateDeploymentsAsync(
                    paths, game, [old, other], result, CancellationToken.None);
                await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM DeploymentRegistry WHERE ModId = $mod AND FileName = $name;";
                command.Parameters.AddWithValue("$mod", other.Id.ToString("D"));
                command.Parameters.AddWithValue("$name", "shared.cfg");
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    StagedFileConflictCheck.RevalidateDeploymentsAsync(
                        paths, game, [old, other], result, CancellationToken.None));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("unknown-method")]
    public async Task StagedUnityCheckDoesNotConfirmUnverifiedActiveDeployment(string state)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayStagedUnityTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game"), EngineName = "Unity" };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var old = await CreateUnityModAsync(paths, game, "old", "old.cfg", "old");
            var other = await CreateUnityModAsync(paths, game, "other", "shared.cfg", "other");
            var mods = new SqliteModRepository(paths);
            await mods.UpsertAsync(old);
            await mods.UpsertAsync(other);
            await InsertActiveUnityDeploymentAsync(paths, game, old, "old.cfg", "old.cfg");
            if (state != "missing")
                await InsertActiveUnityDeploymentAsync(paths, game, other, "shared.cfg", "shared.cfg");
            if (state == "changed")
            {
                var destination = Path.Combine(game.InstallPath, "BepInEx", "config", "shared.cfg");
                var timestamp = File.GetLastWriteTimeUtc(destination);
                await File.WriteAllTextAsync(destination, "stale");
                File.SetLastWriteTimeUtc(destination, timestamp);
            }
            if (state == "unknown-method")
            {
                await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE DeploymentRegistry SET Method = 'UNKNOWN' WHERE ModId = $mod;";
                command.Parameters.AddWithValue("$mod", other.Id.ToString("D"));
                await command.ExecuteNonQueryAsync();
            }
            var staged = Path.Combine(paths.ModsDirectory, "staged");
            var stagedFile = Path.Combine(staged, "BepInEx", "config", "shared.cfg");
            Directory.CreateDirectory(Path.GetDirectoryName(stagedFile)!);
            await File.WriteAllTextAsync(stagedFile, "new");

            var result = await StagedFileConflictCheck.EvaluateAsync(
                paths, game, old, old, staged, [old, other], CancellationToken.None);

            Assert.Empty(result.Conflicts);
            Assert.Contains(result.Warnings, warning => warning.Contains("other", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task InsertActiveUnityDeploymentAsync(
        AppDataPaths paths, Game game, Mod mod, string sourceName, string destinationName)
    {
        var source = Path.Combine(
            ModLibraryService.GetWorkDirectory(mod.ArchivePath!, false), "BepInEx", "config", sourceName);
        var destination = Path.Combine(game.InstallPath, "BepInEx", "config", destinationName);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source)));
        await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DeploymentRegistry
                (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
            VALUES ($game, $mod, $name, $source, $destination, 'COPY', $hash, $size, $time);
            """;
        command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
        command.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
        command.Parameters.AddWithValue("$name", destinationName);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$destination", destination);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$size", new FileInfo(source).Length);
        command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Mod> CreateUnityModAsync(
        AppDataPaths paths, Game game, string name, string fileName, string content,
        string loader = "BepInEx")
    {
        var directory = Path.Combine(paths.ModsDirectory, name);
        var work = Path.Combine(directory, "_work");
        var config = loader == "BepInEx"
            ? Path.Combine(work, "BepInEx", "config")
            : Path.Combine(work, "MelonLoader", "Mods");
        Directory.CreateDirectory(config);
        await File.WriteAllTextAsync(Path.Combine(config, fileName), content);
        await File.WriteAllTextAsync(Path.Combine(work, "manifest.json"),
            $$"""{"name":"Fixture-Mod","version_number":"1.0.0","loader":"{{loader}}","dependencies":[]}""");
        var archive = Path.Combine(directory, "mod.zip");
        using (ZipFile.Open(archive, ZipArchiveMode.Create)) { }
        var mod = new Mod
        {
            GameId = game.Id,
            Name = name,
            ArchivePath = archive,
            Format = "ZIP",
            ModType = loader + " Mod",
            Status = "AKTYWNY"
        };
        var identity = await ModIdentityAnalyzer.AnalyzeAsync(game, mod.Id, archive, work);
        return mod with { Identity = identity };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedArchiveIsPinnedAndMustMatchShieldHash(bool modified)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayUpdateShieldTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            var archive = Path.Combine(paths.ModsDirectory, "update.zip");
            var bytes = "clean archive"u8.ToArray();
            await File.WriteAllBytesAsync(archive, bytes);
            if (modified)
                await File.WriteAllTextAsync(archive, "changed archive");
            var scan = new RelayShieldScanResult
            {
                TargetPath = archive,
                TargetName = "fixture",
                Status = "CLEAN",
                ExitCode = 0,
                Output = "",
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
            };
            var prepared = new ModImportResult
            {
                Name = "Mod", ArchivePath = archive, ArchiveSize = bytes.Length,
                Format = "ZIP", ModType = "Mod", Status = "WYŁĄCZONY",
                CopiedFiles = [], BackupFiles = [], ArchiveScan = scan
            };
            var service = new ModUpdateApplyService(
                UnusedProxy<IGameRepository>(), UnusedProxy<IModRepository>(),
                UnusedProxy<IModConnectSourceRepository>(), UnusedProxy<IConnectService>(),
                UnusedProxy<IModUpdateDownloadService>(), new StubUpdateDetectionService([]),
                UnusedProxy<IModLibraryService>(), new ModWarehouseService(paths),
                UnusedProxy<IGameOperationState>(), UnusedProxy<IRunningGameDetector>(),
                UnusedProxy<ISafeScanService>(), UnusedProxy<IModDependencyCheckService>(),
                UnusedProxy<IModConflictCheckService>());
            var method = typeof(ModUpdateApplyService).GetMethod(
                "PinVerifiedUpdateArchiveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var task = Assert.IsAssignableFrom<Task<SafeFileHandle>>(
                method.Invoke(service, [prepared, CancellationToken.None]));

            if (modified)
                await Assert.ThrowsAsync<InvalidDataException>(() => task);
            else
            {
                using var lease = await task;
                if (OperatingSystem.IsWindows())
                    Assert.Throws<IOException>(() => File.WriteAllText(archive, "replacement"));
            }
            await File.WriteAllTextAsync(archive, "after release");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("changed", false)]
    [InlineData("missing-hash", false)]
    [InlineData("pck-empty", true)]
    [InlineData("pck-nonempty", false)]
    public async Task PreparedWorkMustMatchShieldEvidence(string state, bool accepted)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayUpdateShieldTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "content.txt");
            if (!state.StartsWith("pck", StringComparison.Ordinal))
                await File.WriteAllTextAsync(file, "clean");
            var hashMethod = typeof(RelayShieldService).GetMethod(
                "CalculateTargetHashAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var hash = await Assert.IsAssignableFrom<Task<string>>(
                hashMethod.Invoke(null, [root, CancellationToken.None, null]));
            if (state == "changed")
            {
                var previousTime = File.GetLastWriteTimeUtc(file);
                await File.WriteAllTextAsync(file, "other");
                File.SetLastWriteTimeUtc(file, previousTime);
            }
            if (state == "pck-nonempty")
                await File.WriteAllTextAsync(file, "unexpected");
            var scan = new RelayShieldScanResult
            {
                TargetPath = root,
                TargetName = "fixture",
                Status = "CLEAN",
                ExitCode = 0,
                Output = "",
                Sha256 = state == "missing-hash" ? "" : hash
            };
            var prepared = new ModImportResult
            {
                Name = "Mod",
                ArchivePath = "",
                ArchiveSize = 0,
                Format = state.StartsWith("pck", StringComparison.Ordinal) ? "PCK" : "ZIP",
                ModType = "Mod",
                Status = "WYŁĄCZONY",
                CopiedFiles = [],
                BackupFiles = [],
                ExtractedScan = scan
            };
            var method = typeof(ModUpdateApplyService).GetMethod(
                "VerifyPreparedWorkAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var task = Assert.IsAssignableFrom<Task>(method.Invoke(
                null, [prepared, root, CancellationToken.None]));

            if (accepted)
                await task;
            else
                await Assert.ThrowsAsync<InvalidDataException>(() => task);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("modified")]
    [InlineData("new-directory")]
    [InlineData("old-work-modified")]
    public async Task RollbackPreservesChangedNewWorkContent(string state)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayUpdateRollbackTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mod = new Mod { GameId = game.Id, Name = "Mod" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var work = Path.Combine(paths.ModsDirectory, "fixture", "_work");
            var backup = Path.Combine(paths.ModsDirectory, "fixture", "_work-old");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(backup);
            await File.WriteAllTextAsync(Path.Combine(work, "new.txt"), "new content");
            await File.WriteAllTextAsync(Path.Combine(backup, "old.txt"), "old content");
            var manifest = await WriteOldWorkManifestAsync(root, "old content");
            var fingerprintMethod = typeof(ModUpdateApplyService).GetMethod(
                "CalculateWorkFingerprintAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var fingerprint = await Assert.IsAssignableFrom<Task<string>>(
                fingerprintMethod.Invoke(null, [work, CancellationToken.None]));
            if (state == "modified")
                await File.WriteAllTextAsync(Path.Combine(work, "new.txt"), "user changes");
            if (state == "new-directory")
                Directory.CreateDirectory(Path.Combine(work, "user-folder"));
            if (state == "old-work-modified")
                await File.WriteAllTextAsync(Path.Combine(backup, "old.txt"), "modified old content");
            var service = new ModUpdateApplyService(
                UnusedProxy<IGameRepository>(), repository, repository,
                UnusedProxy<IConnectService>(), UnusedProxy<IModUpdateDownloadService>(),
                new StubUpdateDetectionService([]), UnusedProxy<IModLibraryService>(),
                new ModWarehouseService(paths), UnusedProxy<IGameOperationState>(),
                UnusedProxy<IRunningGameDetector>(), UnusedProxy<ISafeScanService>(),
                UnusedProxy<IModDependencyCheckService>(), UnusedProxy<IModConflictCheckService>());
            var source = new ModConnectSource
            {
                ModId = mod.Id, GameId = game.Id, Platform = ConnectPlatform.Unknown,
                Status = ConnectSourceStatus.Unknown
            };
            var method = typeof(ModUpdateApplyService).GetMethod(
                "RollBackAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var task = Assert.IsAssignableFrom<Task<IReadOnlyList<string>>>(method.Invoke(service,
                [game, mod, source, CreateUpdate(), null, backup, work, fingerprint, manifest,
                    true, true, false, false, false, false, CancellationToken.None]));
            var errors = await task;

            if (state == "unchanged")
            {
                Assert.Empty(errors);
                Assert.Equal("old content", await File.ReadAllTextAsync(Path.Combine(work, "old.txt")));
            }
            else
            {
                Assert.Single(errors);
                Assert.True(File.Exists(Path.Combine(backup, "old.txt")));
                Assert.True(File.Exists(Path.Combine(work, "new.txt")));
                if (state == "new-directory")
                    Assert.True(Directory.Exists(Path.Combine(work, "user-folder")));
                else if (state == "modified")
                    Assert.Equal("user changes", await File.ReadAllTextAsync(Path.Combine(work, "new.txt")));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("modified")]
    [InlineData("unchanged")]
    [InlineData("missing")]
    public async Task PreviousVersionRestorePreservesUnknownWorkingFiles(string state)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayUpdateRecoveryTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            var modDirectory = Path.Combine(paths.ModsDirectory, "fixture");
            var work = Path.Combine(modDirectory, "_work");
            var backup = Path.Combine(paths.BackupsDirectory, "fixture");
            Directory.CreateDirectory(backup);
            var bytes = "previous content"u8.ToArray();
            await File.WriteAllBytesAsync(Path.Combine(backup, "config.txt"), bytes);
            var manifest = Path.Combine(paths.BackupsDirectory, "manifest.json");
            await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new[]
            {
                new
                {
                    RelativePath = "config.txt",
                    Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                    Size = bytes.Length
                }
            }));
            if (state != "missing")
            {
                Directory.CreateDirectory(work);
                await File.WriteAllTextAsync(Path.Combine(work, "config.txt"),
                    state == "modified" ? "user changes" : "previous content");
            }
            var game = new Game { Name = "Game", InstallPath = root };
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Mod",
                ArchivePath = Path.Combine(modDirectory, "old.zip")
            };
            var transaction = new ModUpdateTransaction
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                ModId = mod.Id,
                ModName = mod.Name,
                State = ModUpdateTransactionState.RecoveryFailed,
                BackupDirectory = backup,
                OldModJson = "{}",
                OldSourceJson = "{}",
                OldWorkDirectory = work,
                OldWorkBackupDirectory = backup,
                WorkManifestPath = manifest,
                StartedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            var service = new ModUpdateApplyService(
                UnusedProxy<IGameRepository>(), UnusedProxy<IModRepository>(),
                UnusedProxy<IModConnectSourceRepository>(), UnusedProxy<IConnectService>(),
                UnusedProxy<IModUpdateDownloadService>(), new StubUpdateDetectionService([]),
                UnusedProxy<IModLibraryService>(), new ModWarehouseService(paths),
                UnusedProxy<IGameOperationState>(), UnusedProxy<IRunningGameDetector>(),
                UnusedProxy<ISafeScanService>(), UnusedProxy<IModDependencyCheckService>(),
                UnusedProxy<IModConflictCheckService>());
            var method = typeof(ModUpdateApplyService).GetMethod(
                "RestoreWorkDirectoryAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var task = Assert.IsAssignableFrom<Task>(
                method.Invoke(service, [transaction, mod, CancellationToken.None]));

            if (state == "modified")
                await Assert.ThrowsAsync<InvalidDataException>(() => task);
            else
                await task;
            Assert.Equal(state == "modified" ? "user changes" : "previous content",
                await File.ReadAllTextAsync(Path.Combine(work, "config.txt")));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(backup, "config.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackPreservesWorkingDirectoriesWhenNewDeploymentCannotBeWithdrawn(bool missingMod)
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayUpdateRollbackTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var oldMod = new Mod { GameId = game.Id, Name = "Mod", Version = "1.0", Status = "AKTYWNY" };
            var newMod = oldMod with { Version = "2.0" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(newMod);
            if (missingMod)
                await repository.DeleteAsync(newMod.Id);
            var work = Path.Combine(paths.ModsDirectory, "fixture", "new-work");
            var backup = Path.Combine(paths.ModsDirectory, "fixture", "old-work");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(backup);
            await File.WriteAllTextAsync(Path.Combine(work, "new.txt"), "new content");
            await File.WriteAllTextAsync(Path.Combine(backup, "old.txt"), "old content");
            var manifest = await WriteOldWorkManifestAsync(root, "old content");
            var library = DispatchProxy.Create<IModLibraryService, FailedWithdrawalProxy>();
            var service = new ModUpdateApplyService(
                UnusedProxy<IGameRepository>(), repository, repository,
                UnusedProxy<IConnectService>(), UnusedProxy<IModUpdateDownloadService>(),
                new StubUpdateDetectionService([]), library,
                new ModWarehouseService(paths), UnusedProxy<IGameOperationState>(),
                UnusedProxy<IRunningGameDetector>(), UnusedProxy<ISafeScanService>(),
                UnusedProxy<IModDependencyCheckService>(), UnusedProxy<IModConflictCheckService>());
            var method = typeof(ModUpdateApplyService).GetMethod(
                "RollBackAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var source = new ModConnectSource
            {
                ModId = oldMod.Id,
                GameId = game.Id,
                Platform = ConnectPlatform.Unknown,
                Status = ConnectSourceStatus.Unknown
            };

            var task = Assert.IsAssignableFrom<Task<IReadOnlyList<string>>>(method.Invoke(service,
                [game, oldMod, source, CreateUpdate(), null, backup, work, null, manifest,
                    true, true, true, true, true, false, CancellationToken.None]));
            var errors = await task;

            Assert.Single(errors);
            Assert.Contains(missingMod ? "Nie znaleziono rekordu" : "withdrawal failed", errors[0]);
            Assert.Equal("new content", await File.ReadAllTextAsync(Path.Combine(work, "new.txt")));
            Assert.Equal("old content", await File.ReadAllTextAsync(Path.Combine(backup, "old.txt")));
            var persisted = await repository.GetByGameAsync(game.Id);
            if (missingMod)
                Assert.Empty(persisted);
            else
                Assert.Equal("2.0", Assert.Single(persisted).Version);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RollbackReportsFailureWhenSourceCannotBeRestored()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayUpdateRollbackTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mod = new Mod { GameId = game.Id, Name = "Mod" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var oldSource = new ModConnectSource
            {
                ModId = mod.Id,
                GameId = game.Id,
                Platform = ConnectPlatform.NexusMods,
                PlatformGameId = "skyrim",
                PlatformModId = "321",
                Status = ConnectSourceStatus.Confirmed,
                RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
                LastVerifiedAt = DateTimeOffset.UtcNow
            };
            await repository.SetManualSourceAsync(oldSource with
            {
                Status = ConnectSourceStatus.Manual,
                RecognitionMethod = ConnectRecognitionMethod.Manual,
                LastVerifiedAt = null
            });
            var service = new ModUpdateApplyService(
                UnusedProxy<IGameRepository>(), repository, repository,
                UnusedProxy<IConnectService>(), UnusedProxy<IModUpdateDownloadService>(),
                new StubUpdateDetectionService([]), UnusedProxy<IModLibraryService>(),
                UnusedProxy<IModWarehouseService>(), UnusedProxy<IGameOperationState>(),
                UnusedProxy<IRunningGameDetector>(), UnusedProxy<ISafeScanService>(),
                UnusedProxy<IModDependencyCheckService>(), UnusedProxy<IModConflictCheckService>());
            var method = typeof(ModUpdateApplyService).GetMethod(
                "RollBackAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var task = Assert.IsAssignableFrom<Task<IReadOnlyList<string>>>(method.Invoke(service,
                [game, mod, oldSource, CreateUpdate(), null, null, null, null, null,
                    false, false, false, false, false, true, CancellationToken.None]));
            var errors = await task;

            Assert.Contains(errors, error => error.Contains("źródła CONNECT", StringComparison.Ordinal));
            Assert.Equal(ConnectSourceStatus.Manual, (await repository.GetAsync(game.Id, mod.Id))!.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(ModIdentityConfidence.Confirmed, ModDependencyCheckStatus.VersionMismatch, true)]
    [InlineData(ModIdentityConfidence.Inferred, ModDependencyCheckStatus.VersionMismatch, false)]
    [InlineData(ModIdentityConfidence.Confirmed, ModDependencyCheckStatus.Unknown, false)]
    public void NewGameVersionRequirementBlocksOnlyConfirmedMismatch(
        ModIdentityConfidence confidence,
        ModDependencyCheckStatus status,
        bool expected)
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var record = new ModDependencyCheckRecord
        {
            GameId = gameId,
            SourceModId = modId,
            CheckedAt = DateTimeOffset.UtcNow,
            Results =
            [
                new ModDependencyCheckResult
                {
                    GameId = gameId,
                    RootModId = modId,
                    DeclaringModId = modId,
                    Kind = ModDependencyKind.GameVersion,
                    TargetKind = ModDependencyTargetKind.Game,
                    Status = status,
                    Confidence = confidence,
                    RequiredVersion = "2.0",
                    RawDeclaration = "game >= 2.0",
                    Source = "manifest",
                    Reason = "Fixture"
                }
            ]
        };
        var method = typeof(ModUpdateApplyService).GetMethod(
            "HasNewRequiredDependencyFailure", BindingFlags.Static | BindingFlags.NonPublic)!;

        Assert.Equal(expected, method.Invoke(null, [Array.Empty<ModDependencyCheckRecord>(), new[] { record }]));
        Assert.Equal(false, method.Invoke(null, [new[] { record }, new[] { record }]));
    }

    [Fact]
    public async Task RefusesUpdateWhenGameOperationIsAlreadyBusy()
    {
        var update = CreateUpdate();
        var operations = new BusyGameOperationState();
        var service = CreateService([update], operations);

        var result = await service.ApplyAsync(update);

        Assert.False(result.Succeeded);
        Assert.Contains("Inna operacja", result.Message, StringComparison.Ordinal);
        Assert.Equal(1, operations.TryBeginCount);
    }

    [Theory]
    [InlineData(true, ModConflictConfidence.High, false, false)]
    [InlineData(false, ModConflictConfidence.High, true, false)]
    [InlineData(false, ModConflictConfidence.Low, false, true)]
    [InlineData(false, ModConflictConfidence.Unknown, false, true)]
    public void PlannedUpdateConflictHandlingBlocksOnlyNewConfirmedConflicts(
        bool conflictAlreadyExisted,
        ModConflictConfidence confidence,
        bool shouldBlock,
        bool shouldWarn)
    {
        var gameId = Guid.NewGuid();
        var finding = new ModConflictCheckFinding
        {
            EdgeId = Guid.NewGuid(),
            ModIds = [Guid.NewGuid(), Guid.NewGuid()],
            State = ModConflictState.FileConflict,
            Reason = "Conflicting fixture files",
            ProblemPaths = ["shared.dat"],
            Severity = ModConflictSeverity.Major,
            Confidence = confidence,
            Source = "fixture",
            Scope = ModConflictScope.Current,
            IsActiveConflict = true
        };
        var before = new ModConflictCheckRecord
        {
            GameId = gameId,
            Status = ModConflictCheckStatus.Clean,
            Findings = conflictAlreadyExisted ? [finding] : [],
            CheckedAt = DateTimeOffset.UtcNow,
            Snapshot = "before"
        };
        var after = before with { Findings = [finding], Snapshot = "after" };
        var method = typeof(ModUpdateApplyService).GetMethod(
            "GetConflictWarnings", BindingFlags.Static | BindingFlags.NonPublic)!;

        if (shouldBlock)
        {
            var error = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, [before, after]));
            Assert.IsType<InvalidOperationException>(error.InnerException);
        }
        else
        {
            var warnings = Assert.IsAssignableFrom<IReadOnlyList<string>>(method.Invoke(null, [before, after]));
            Assert.Equal(shouldWarn ? 1 : 0, warnings.Count);
        }
    }

    [Fact]
    public async Task RefusesStaleNotificationBeforeBeginningGameOperation()
    {
        var update = CreateUpdate();
        var operations = new BusyGameOperationState();
        var service = CreateService([], operations);

        var result = await service.ApplyAsync(update);

        Assert.False(result.Succeeded);
        Assert.Contains("zmieniła się", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, operations.TryBeginCount);
    }

    [Theory]
    [InlineData(ConnectSourceStatus.Confirmed, "game", "Team-Mod", "Team-Mod", false, true)]
    [InlineData(ConnectSourceStatus.Potential, "game", "Team-Mod", "Team-Mod", false, false)]
    [InlineData(ConnectSourceStatus.Confirmed, null, "Team-Mod", "Team-Mod", false, false)]
    [InlineData(ConnectSourceStatus.Confirmed, "game", null, "Team-Mod", false, false)]
    [InlineData(ConnectSourceStatus.Confirmed, "game", "Team-Mod", "Other-Mod", false, false)]
    [InlineData(ConnectSourceStatus.Confirmed, "game", "Team-Mod", "Team-Mod", true, false)]
    public async Task ManualUpdateRequiresFreshConfirmedExactSource(
        ConnectSourceStatus status,
        string? gameId,
        string? modId,
        string candidatePackageId,
        bool stale,
        bool expected)
    {
        var update = CreateUpdate();
        var game = new Game { Id = update.GameId, Name = "Game", InstallPath = Path.GetTempPath() };
        var mod = new Mod { Id = update.ModId, GameId = game.Id, Name = "Test mod" };
        var source = new ModConnectSource
        {
            GameId = game.Id,
            ModId = mod.Id,
            Platform = update.Platform,
            PlatformGameId = gameId,
            PlatformModId = modId,
            PackageId = "Team-Mod",
            Status = ConnectSourceStatus.Confirmed
        };
        var candidate = source with
        {
            Status = status,
            PackageId = candidatePackageId,
            DownloadedFileId = update.AvailableFileId,
            InstalledVersion = update.AvailableVersion
        };
        var connect = DispatchProxy.Create<IConnectService, MatchConnectProxy>();
        ((MatchConnectProxy)connect).Lookup = new ConnectPlatformLookupResult
        {
            Platform = update.Platform,
            Status = ConnectPlatformOperationStatus.Succeeded,
            IsStale = stale,
            Sources = [candidate]
        };
        var service = CreateService([], new BusyGameOperationState(), connect);
        var prepared = new ModImportResult
        {
            Name = "Test mod",
            ArchivePath = Path.Combine(Path.GetTempPath(), "fixture.zip"),
            ArchiveSize = 1,
            Format = "ZIP",
            ModType = "Test",
            Status = "WYŁĄCZONY",
            CopiedFiles = [],
            BackupFiles = []
        };
        var method = typeof(ModUpdateApplyService).GetMethod(
            "MatchesSelectedSourceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var task = Assert.IsAssignableFrom<Task<bool>>(
            method.Invoke(service, [game, mod, source, update, prepared, CancellationToken.None]));
        Assert.Equal(expected, await task);
    }

    [Fact]
    public async Task OffersPreviousVersionRestoreOnlyForVerifiedBackup()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayRestoreTest", Guid.NewGuid().ToString("N"));
        var paths = new AppDataPaths(root);
        paths.EnsureDirectories();
        try
        {
            var (transaction, mod, archiveBackup) = await CreateRestoreFixtureAsync(paths);
            var service = CreateRestoreService(paths, transaction, mod);

            var availability = await service.GetPreviousVersionRestoreAvailabilityAsync(
                mod.GameId,
                mod.Id);

            Assert.True(availability.IsAvailable);
            Assert.Equal("1.0", availability.Version);
        }
        finally
        {
            if (Directory.Exists(paths.RootDirectory))
                Directory.Delete(paths.RootDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task HidesPreviousVersionRestoreWhenBackupHashDoesNotMatch()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayRestoreTest", Guid.NewGuid().ToString("N"));
        var paths = new AppDataPaths(root);
        paths.EnsureDirectories();
        try
        {
            var (transaction, mod, archiveBackup) = await CreateRestoreFixtureAsync(paths);
            await File.WriteAllTextAsync(archiveBackup, "modified backup");
            var service = CreateRestoreService(paths, transaction, mod);

            var availability = await service.GetPreviousVersionRestoreAvailabilityAsync(
                mod.GameId,
                mod.Id);

            Assert.False(availability.IsAvailable);
            Assert.Contains("SHA-256", availability.Diagnostic, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(paths.RootDirectory))
                Directory.Delete(paths.RootDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task HidesPreviousVersionRestoreWhenWorkContainsUnknownFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "RelayRestoreTest", Guid.NewGuid().ToString("N"));
        var paths = new AppDataPaths(root);
        paths.EnsureDirectories();
        try
        {
            var (transaction, mod, _) = await CreateRestoreFixtureAsync(paths);
            Directory.CreateDirectory(transaction.OldWorkDirectory!);
            await File.WriteAllTextAsync(Path.Combine(transaction.OldWorkDirectory!, "user.txt"), "keep");
            var service = CreateRestoreService(paths, transaction, mod, new GameOperationState());

            var availability = await service.GetPreviousVersionRestoreAvailabilityAsync(mod.GameId, mod.Id);
            var result = await service.RestorePreviousVersionAsync(mod.GameId, mod.Id);

            Assert.False(availability.IsAvailable);
            Assert.Contains("nieznane pliki", availability.Diagnostic, StringComparison.OrdinalIgnoreCase);
            Assert.False(result.RollbackCompleted);
            Assert.Contains("nieznane pliki", result.Description, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(transaction.OldWorkDirectory!, "user.txt")));
        }
        finally
        {
            if (Directory.Exists(paths.RootDirectory))
                Directory.Delete(paths.RootDirectory, recursive: true);
        }
    }

    private static async Task<string> WriteOldWorkManifestAsync(string root, string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        var manifest = Path.Combine(root, "work-manifest.json");
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new[]
        {
            new
            {
                RelativePath = "old.txt",
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                Size = bytes.Length
            }
        }));
        return manifest;
    }

    private static async Task<(ModUpdateTransaction Transaction, Mod CurrentMod, string ArchiveBackup)>
        CreateRestoreFixtureAsync(AppDataPaths paths)
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var oldArchivePath = Path.Combine(paths.ModsDirectory, gameId.ToString("N"), "old.pck");
        var currentMod = new Mod
        {
            Id = modId,
            GameId = gameId,
            Name = "Test mod",
            Version = "2.0",
            ArchivePath = Path.Combine(paths.ModsDirectory, gameId.ToString("N"), "current.pck"),
            Format = "PCK"
        };
        var oldMod = currentMod with
        {
            Version = "1.0",
            ArchivePath = oldArchivePath
        };
        var backupDirectory = Path.Combine(paths.BackupsDirectory, "Updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backupDirectory);
        var archiveBackup = Path.Combine(backupDirectory, "previous.archive");
        var archiveBytes = "verified previous package"u8.ToArray();
        await File.WriteAllBytesAsync(archiveBackup, archiveBytes);
        var transaction = new ModUpdateTransaction
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            ModId = modId,
            ModName = currentMod.Name,
            State = ModUpdateTransactionState.Completed,
            BackupDirectory = backupDirectory,
            OldModJson = JsonSerializer.Serialize(oldMod),
            OldSourceJson = "{}",
            OldArchivePath = oldArchivePath,
            OldArchiveSha256 = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant(),
            OldWorkDirectory = Path.Combine(Path.GetDirectoryName(oldArchivePath)!, "_work"),
            StartedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        return (transaction, currentMod, archiveBackup);
    }

    private static ModUpdateApplyService CreateRestoreService(
        AppDataPaths paths,
        ModUpdateTransaction transaction,
        Mod currentMod,
        IGameOperationState? operations = null) =>
        new(
            UnusedProxy<IGameRepository>(),
            new StubModRepository(currentMod),
            UnusedProxy<IModConnectSourceRepository>(),
            UnusedProxy<IConnectService>(),
            UnusedProxy<IModUpdateDownloadService>(),
            new StubUpdateDetectionService([]),
            UnusedProxy<IModLibraryService>(),
            new ModWarehouseService(paths),
            operations ?? UnusedProxy<IGameOperationState>(),
            UnusedProxy<IRunningGameDetector>(),
            UnusedProxy<ISafeScanService>(),
            UnusedProxy<IModDependencyCheckService>(),
            UnusedProxy<IModConflictCheckService>(),
            updateTransactions: new StubUpdateTransactionRepository(transaction),
            appDataPaths: paths,
            loadOrders: UnusedProxy<IModLoadOrderService>());

    private static ModUpdateApplyService CreateService(
        IReadOnlyList<ModUpdateNotification> notifications,
        BusyGameOperationState operations,
        IConnectService? connect = null) =>
        new(
            UnusedProxy<IGameRepository>(),
            UnusedProxy<IModRepository>(),
            UnusedProxy<IModConnectSourceRepository>(),
            connect ?? UnusedProxy<IConnectService>(),
            UnusedProxy<IModUpdateDownloadService>(),
            new StubUpdateDetectionService(notifications),
            UnusedProxy<IModLibraryService>(),
            UnusedProxy<IModWarehouseService>(),
            operations,
            UnusedProxy<IRunningGameDetector>(),
            UnusedProxy<ISafeScanService>(),
            UnusedProxy<IModDependencyCheckService>(),
            UnusedProxy<IModConflictCheckService>());

    private static ModUpdateNotification CreateUpdate() =>
        new()
        {
            Id = "update-1",
            GameId = Guid.NewGuid(),
            ModId = Guid.NewGuid(),
            GameName = "Test game",
            ModName = "Test mod",
            Platform = ConnectPlatform.Thunderstore,
            SourceSignature = "source-signature",
            InstalledVersion = "1.0.0",
            AvailableVersion = "2.0.0",
            AvailableFileId = "file-2",
            Status = ModUpdateStatus.UpdateAvailable
        };

    private static T UnusedProxy<T>() where T : class =>
        DispatchProxy.Create<T, UnusedServiceProxy<T>>();

    public class UnusedServiceProxy<T> : DispatchProxy where T : class
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException(
                $"Unexpected call to unused service method {targetMethod?.Name ?? "unknown"}.");
    }

    public class MatchConnectProxy : DispatchProxy
    {
        public ConnectPlatformLookupResult? Lookup { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IConnectService.FindMatchesAsync)
                ? Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>([Lookup!])
                : throw new InvalidOperationException($"Unexpected CONNECT call: {targetMethod?.Name}");
    }

    public class FailedWithdrawalProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IModLibraryService.DisableAsync)
                ? Task.FromResult(new ModImportResult
                {
                    Name = "Mod",
                    ArchivePath = "",
                    ArchiveSize = 0,
                    Format = "ZIP",
                    ModType = "Mod",
                    Status = "BŁĄD",
                    ErrorMessage = "withdrawal failed",
                    CopiedFiles = [],
                    BackupFiles = []
                })
                : throw new InvalidOperationException($"Unexpected library call: {targetMethod?.Name}");
    }

    public class RecoveryGateProxy : DispatchProxy
    {
        public bool Blocked { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name is nameof(IRunningGameDetector.IsRunningAsync) or nameof(ISafeScanService.HasPendingRecoveryAsync)
                ? Task.FromResult(Blocked)
                : throw new InvalidOperationException($"Unexpected recovery gate call: {targetMethod?.Name}");
    }

    public class ProcessCrashConnectProxy : DispatchProxy
    {
        public ModConnectSource? ConfirmedMatch { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IConnectService.FindMatchesAsync)
                ? Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>(
                [
                    new ConnectPlatformLookupResult
                    {
                        Platform = ConfirmedMatch!.Platform,
                        Status = ConnectPlatformOperationStatus.Succeeded,
                        Sources = [ConfirmedMatch]
                    }
                ])
                : throw new InvalidOperationException(
                    $"Unexpected offline CONNECT worker call: {targetMethod?.Name}");
    }

    private sealed class ProcessCrashUpdateDetectionService(
        ModUpdateNotification notification) : IModUpdateDetectionService
    {
        public Task BeginApplicationSessionAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<ModUpdateCheckResult> CheckModAsync(
            Guid gameId,
            Guid modId,
            bool force = false,
            CancellationToken cancellationToken = default) =>
            gameId == notification.GameId && modId == notification.ModId
                ? Task.FromResult(new ModUpdateCheckResult
                {
                    GameId = notification.GameId,
                    ModId = notification.ModId,
                    SourceSignature = notification.SourceSignature,
                    InstalledVersion = notification.InstalledVersion,
                    Status = ModUpdateStatus.UpdateAvailable,
                    AvailableVersion = notification.AvailableVersion,
                    AvailableFileId = notification.AvailableFileId,
                    GameCompatibility = ModUpdateCompatibility.Compatible,
                    LoaderCompatibility = ModUpdateCompatibility.Compatible,
                    LastAttemptAt = DateTimeOffset.UtcNow,
                    LastSuccessfulCheckAt = DateTimeOffset.UtcNow
                })
                : throw new InvalidOperationException("The update worker requested an unexpected mod.");

        public Task CheckDueAsync(
            Game game,
            IReadOnlyList<Mod> gameMods,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ModUpdateNotification>> GetActiveNotificationsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModUpdateNotification>>([notification]);

        public Task<bool> MarkNotificationReadAsync(
            string notificationId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task InvalidateAsync(
            Guid gameId,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class PauseAfterWithdrawalProgress(
        string markerPath,
        int workerProcessId) : IProgress<ModUpdateApplyProgress>
    {
        private int _paused;

        public void Report(ModUpdateApplyProgress value)
        {
            if (value.Phase != ModUpdateApplyPhase.Installing
                || Interlocked.Exchange(ref _paused, 1) != 0)
            {
                return;
            }

            var marker = JsonSerializer.Serialize(new UpdateCrashMarker(
                workerProcessId,
                value.Phase.ToString(),
                DateTimeOffset.UtcNow));
            var temporaryPath = markerPath + ".tmp";
            File.WriteAllText(temporaryPath, marker);
            File.Move(temporaryPath, markerPath);
            using var pause = new ManualResetEventSlim(false);
            pause.Wait();
        }
    }

    public class SuccessfulRecoveryProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name;
            if (name == nameof(IRunningGameDetector.IsRunningAsync)
                || name == nameof(ISafeScanService.HasPendingRecoveryAsync))
                return Task.FromResult(false);
            if (name == nameof(IRelayShieldService.GetStatusAsync))
                return Task.FromResult(new RelayShieldStatus
                {
                    IsAvailable = true,
                    IsEnabled = true,
                    IsRealTimeProtectionEnabled = true,
                    MpCmdRunPath = "synthetic-test-stub-not-executed"
                });
            if (name == nameof(IRelayShieldService.ScanAsync))
                return CreateCleanScanAsync((string)args![0]!);
            if (name == nameof(IRelayShieldService.ReportProgress))
                return null;
            if (targetMethod?.DeclaringType == typeof(IModDependencyCheckService)
                && name is nameof(IModDependencyCheckService.CheckAsync)
                    or nameof(IModDependencyCheckService.EvaluateAsync))
            {
                return CreateDependencyRecords((Game)args![0]!, (IReadOnlyList<Mod>)args[1]!);
            }
            if (targetMethod?.DeclaringType == typeof(IModDependencyCheckService)
                && name == nameof(IModDependencyCheckService.EvaluatePlannedAsync))
            {
                return CreateDependencyRecords((Game)args![0]!, (IReadOnlyList<Mod>)args[1]!);
            }
            if (targetMethod?.DeclaringType == typeof(IModDependencyCheckService)
                && name == nameof(IModDependencyCheckService.GetResultsAsync))
            {
                return Task.FromResult<IReadOnlyList<ModDependencyCheckRecord>>([]);
            }
            if (targetMethod?.DeclaringType == typeof(IModConflictCheckService)
                && name is nameof(IModConflictCheckService.CheckAsync)
                    or nameof(IModConflictCheckService.CheckCurrentContentWithoutPersistingAsync))
                return Task.FromResult(new ModConflictCheckRecord
                {
                    GameId = ((Game)args![0]!).Id,
                    Status = ModConflictCheckStatus.Clean,
                    Snapshot = "synthetic-clean",
                    CheckedAt = DateTimeOffset.UtcNow
                });
            if (name == nameof(IModLoadOrderService.EvaluatePlannedAsync))
                return Task.FromResult(new ModLoadOrderRecord
                {
                    GameId = ((Game)args![0]!).Id,
                    Engine = "GE",
                    Status = ModLoadOrderStatus.NotRequired,
                    Snapshot = "synthetic-not-required",
                    EvaluatedAt = DateTimeOffset.UtcNow
                });
            if (name == nameof(IModLoadOrderService.RefreshAsync))
                return Task.FromResult(new ModLoadOrderRecord
                {
                    GameId = ((Game)args![0]!).Id,
                    Engine = "GE",
                    Status = ModLoadOrderStatus.NotRequired,
                    Snapshot = "synthetic-not-required",
                    EvaluatedAt = DateTimeOffset.UtcNow
                });
            if (name == nameof(IModLoadOrderService.GetAsync))
                return Task.FromResult<ModLoadOrderRecord?>(null);
            if (name == nameof(IModUpdateDetectionService.InvalidateAsync))
                return Task.CompletedTask;
            throw new InvalidOperationException($"Unexpected successful recovery dependency: {targetMethod?.DeclaringType?.Name}.{name}");
        }

        private static async Task<RelayShieldScanResult> CreateCleanScanAsync(string path)
        {
            byte[] hashBytes;
            long size;
            if (Directory.Exists(path))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                size = 0;
                foreach (var filePath in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Order(StringComparer.OrdinalIgnoreCase))
                {
                    var relativePath = Path.GetRelativePath(path, filePath);
                    hash.AppendData(System.Text.Encoding.UTF8.GetBytes(relativePath));
                    await using var file = File.OpenRead(filePath);
                    var fileHash = await SHA256.HashDataAsync(file);
                    hash.AppendData(fileHash);
                    size += new FileInfo(filePath).Length;
                }
                hashBytes = hash.GetHashAndReset();
            }
            else
            {
                await using var stream = File.OpenRead(path);
                hashBytes = await SHA256.HashDataAsync(stream);
                size = new FileInfo(path).Length;
            }
            return new RelayShieldScanResult
            {
                TargetPath = path,
                TargetName = Path.GetFileName(path),
                Status = "CLEAN",
                ExitCode = 0,
                Output = "Synthetic clean result; no antivirus scan was run.",
                Sha256 = Convert.ToHexString(hashBytes).ToLowerInvariant(),
                Size = size
            };
        }

        private static Task<IReadOnlyList<ModDependencyCheckRecord>> CreateDependencyRecords(
            Game game,
            IReadOnlyList<Mod> mods) =>
            Task.FromResult<IReadOnlyList<ModDependencyCheckRecord>>(
                mods.Select(mod => new ModDependencyCheckRecord
                {
                    GameId = game.Id,
                    SourceModId = mod.Id,
                    CheckedAt = DateTimeOffset.UtcNow,
                    Snapshot = "synthetic-fixed-dependency-snapshot"
                }).ToArray());
    }

    private sealed class StubUpdateDetectionService(
        IReadOnlyList<ModUpdateNotification> notifications) : IModUpdateDetectionService
    {
        public Task BeginApplicationSessionAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ModUpdateNotification>> GetActiveNotificationsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(notifications);

        public Task<ModUpdateCheckResult> CheckModAsync(
            Guid gameId,
            Guid modId,
            bool force = false,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The update should stop before a platform recheck.");

        public Task CheckDueAsync(
            Game game,
            IReadOnlyList<Mod> gameMods,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The update should stop before a platform recheck.");

        public Task<bool> MarkNotificationReadAsync(
            string notificationId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The update should stop before notification changes.");

        public Task InvalidateAsync(
            Guid gameId,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The update should stop before invalidating cached results.");
    }

    private sealed class NoOpRecoveryUpdateDetectionService : IModUpdateDetectionService
    {
        public Task BeginApplicationSessionAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ModUpdateNotification>> GetActiveNotificationsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModUpdateNotification>>([]);

        public Task<ModUpdateCheckResult> CheckModAsync(
            Guid gameId,
            Guid modId,
            bool force = false,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Recovery must not recheck remote update sources.");

        public Task CheckDueAsync(
            Game game,
            IReadOnlyList<Mod> gameMods,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Recovery must not recheck remote update sources.");

        public Task<bool> MarkNotificationReadAsync(
            string notificationId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Recovery must not change update notifications.");

        public Task InvalidateAsync(
            Guid gameId,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed record UpdateCrashFixture(
        string DataRoot,
        Guid GameId,
        Guid ModId,
        Guid BagId,
        Guid SnapshotId,
        string OldVersion,
        string NewVersion,
        string OldArchivePath,
        string OldArchiveSha256,
        string WorkDirectory,
        Dictionary<string, string> WorkSha256,
        Dictionary<string, string> DeploymentSha256,
        string IndependentFilePath,
        string IndependentFileSha256,
        string MarkerPath);

    private sealed record UpdateCrashWorkerFixture(
        UpdateCrashFixture Descriptor,
        ModUpdateApplyService Service,
        ModUpdateNotification Update,
        string NewArchiveSourcePath);

    private sealed record CrashTestProcess(
        Process Process,
        Task<string> Output,
        Task<string> Error);

    private sealed record UpdateCrashMarker(
        int WorkerProcessId,
        string Phase,
        DateTimeOffset CreatedAt);

    private sealed record UpdateRecoveryWorkerResult(
        int ProcessId,
        bool RollbackCompleted,
        string Description);

    private sealed record UpdateRecoveryVerificationResult(
        int ProcessId,
        bool StateVerified,
        int PendingTransactions);

    private sealed class CaptureUpdateCheckpointProgress(
        string appDataRoot,
        string gameRoot,
        string snapshotRoot) : IProgress<ModUpdateApplyProgress>
    {
        private int _captured;

        public bool Captured => Volatile.Read(ref _captured) == 1;

        public void Report(ModUpdateApplyProgress value)
        {
            if (value.Phase != ModUpdateApplyPhase.Installing
                || Interlocked.CompareExchange(ref _captured, -1, 0) != 0)
            {
                return;
            }

            SqliteConnection.ClearAllPools();
            CopySyntheticDirectory(appDataRoot, Path.Combine(snapshotRoot, "appdata"));
            CopySyntheticDirectory(gameRoot, Path.Combine(snapshotRoot, "game"));
            Volatile.Write(ref _captured, 1);
        }
    }

    private sealed class IsolatedDesktopRelayProcess : IDisposable
    {
        private const uint DesktopAllAccess = 0x01FF;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint StartfUseShowWindow = 0x00000001;
        private const ushort SwHide = 0;
        private const uint WaitObject0 = 0;
        private const uint WaitTimeout = 0x00000102;

        private readonly IntPtr _desktop;
        private readonly IntPtr _process;
        private readonly uint _processId;
        private bool _disposed;

        private IsolatedDesktopRelayProcess(IntPtr desktop, IntPtr process, uint processId)
        {
            _desktop = desktop;
            _process = process;
            _processId = processId;
        }

        public bool IsRunning
        {
            get
            {
                var result = WaitForSingleObject(_process, 0);
                return result switch
                {
                    WaitObject0 => false,
                    WaitTimeout => true,
                    _ => throw new Win32Exception(Marshal.GetLastWin32Error())
                };
            }
        }

        public int ProcessId => checked((int)_processId);

        public int OwnedWindowCountOnCurrentDesktop
        {
            get
            {
                var count = 0;
                EnumWindowsCallback callback = (window, _) =>
                {
                    GetWindowThreadProcessId(window, out var processId);
                    if (processId == _processId)
                        count++;
                    return true;
                };
                var succeeded = EnumWindows(callback, IntPtr.Zero);
                GC.KeepAlive(callback);
                if (!succeeded)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enumerate current desktop windows.");
                return count;
            }
        }

        public int OwnedWindowCountOnTestDesktop
        {
            get
            {
                var count = 0;
                EnumWindowsCallback callback = (window, _) =>
                {
                    GetWindowThreadProcessId(window, out var processId);
                    if (processId == _processId && IsWindowVisible(window))
                        count++;
                    return true;
                };
                var succeeded = EnumDesktopWindows(_desktop, callback, IntPtr.Zero);
                GC.KeepAlive(callback);
                if (!succeeded)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 0 || error == 203)
                        return 0;
                    throw new Win32Exception(error, "Could not enumerate test desktop windows.");
                }
                return count;
            }
        }

        public void RequestGracefulClose()
        {
            var mainWindow = IntPtr.Zero;
            EnumWindowsCallback callback = (window, _) =>
            {
                GetWindowThreadProcessId(window, out var processId);
                if (processId == _processId && IsWindowVisible(window))
                    mainWindow = window;
                return true;
            };
            var succeeded = EnumDesktopWindows(_desktop, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            if (!succeeded)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enumerate test desktop windows.");
            if (mainWindow == IntPtr.Zero)
                throw new InvalidOperationException("Relay has no visible window to close gracefully.");
            if (!PostMessage(mainWindow, 0x0010, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not request graceful Relay shutdown.");
        }

        public static IsolatedDesktopRelayProcess Start(
            string appPath,
            string appDataRoot,
            string testRoot)
        {
            var desktopName = "Relay164Startup-" + Guid.NewGuid().ToString("N");
            var desktop = CreateDesktop(
                desktopName,
                null,
                IntPtr.Zero,
                0,
                DesktopAllAccess,
                IntPtr.Zero);
            if (desktop == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create an inactive test desktop.");

            IntPtr processHandle = IntPtr.Zero;
            try
            {
                EnsureDesktopIsEmpty(desktop);
                var environment = CreateIsolatedEnvironment(appDataRoot, testRoot);
                var environmentBytes = Encoding.Unicode.GetBytes(
                    string.Join('\0', environment.Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0");
                var environmentPointer = Marshal.AllocHGlobal(environmentBytes.Length);
                try
                {
                    Marshal.Copy(environmentBytes, 0, environmentPointer, environmentBytes.Length);
                    var startupInfo = new StartupInfo
                    {
                        Size = (uint)Marshal.SizeOf<StartupInfo>(),
                        Desktop = @"WinSta0\" + desktopName,
                        Flags = StartfUseShowWindow,
                        ShowWindow = SwHide
                    };
                    var commandLine = new StringBuilder($"\"{appPath}\"");
                    if (!CreateProcess(
                            appPath,
                            commandLine,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            bInheritHandles: false,
                            CreateUnicodeEnvironment,
                            environmentPointer,
                            Path.GetDirectoryName(appPath),
                            ref startupInfo,
                            out var processInfo))
                    {
                        throw new Win32Exception(
                            Marshal.GetLastWin32Error(),
                            "Could not start Relay.App.exe on the inactive test desktop.");
                    }

                    processHandle = processInfo.Process;
                    CloseHandle(processInfo.Thread);
                    return new IsolatedDesktopRelayProcess(desktop, processHandle, processInfo.ProcessId);
                }
                finally
                {
                    Marshal.FreeHGlobal(environmentPointer);
                }
            }

            catch
            {
                if (processHandle != IntPtr.Zero)
                {
                    TerminateProcess(processHandle, 1);
                    WaitForSingleObject(processHandle, 5000);
                    CloseHandle(processHandle);
                }
                CloseDesktop(desktop);
                throw;
            }
        }

        private static void EnsureDesktopIsEmpty(IntPtr desktop)
        {
            var count = 0;
            EnumWindowsCallback callback = (_, _) =>
            {
                count++;
                return true;
            };
            var succeeded = EnumDesktopWindows(desktop, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            if (!succeeded)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 0 || error == 203)
                    return;
                throw new Win32Exception(error, "Could not verify that the test desktop is empty.");
            }
            if (count != 0)
                throw new InvalidOperationException("The isolated test desktop was not empty before launch.");
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                if (IsRunning)
                {
                    if (!TerminateProcess(_process, 1))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not stop the isolated Relay process.");
                    if (WaitForSingleObject(_process, 10000) != WaitObject0)
                        throw new TimeoutException("The isolated Relay process did not exit after termination.");
                }
            }
            finally
            {
                CloseHandle(_process);
                CloseDesktop(_desktop);
            }
        }

        private static SortedDictionary<string, string> CreateIsolatedEnvironment(
            string appDataRoot,
            string testRoot)
        {
            var environment = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[]
                     {
                         "PATH", "SystemRoot", "WINDIR", "ProgramFiles", "ProgramFiles(x86)",
                         "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)",
                         "CommonProgramW6432", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
                         "OS", "COMSPEC", "PATHEXT", "DOTNET_ROOT", "DOTNET_ROOT_X64",
                         "DOTNET_MULTILEVEL_LOOKUP"
                     })
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrWhiteSpace(value))
                    environment[name] = value;
            }

            var isolatedTemp = Path.Combine(testRoot, "process-temp");
            Directory.CreateDirectory(isolatedTemp);
            environment["APPDATA"] = Path.Combine(testRoot, "process-roaming");
            environment["LOCALAPPDATA"] = Path.Combine(testRoot, "process-local");
            Directory.CreateDirectory(environment["APPDATA"]);
            Directory.CreateDirectory(environment["LOCALAPPDATA"]);
            environment["TEMP"] = isolatedTemp;
            environment["TMP"] = isolatedTemp;
            environment["RELAY_TEST_DATA_ROOT"] = appDataRoot;
            return environment;
        }

        private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public uint Size;
            public string? Reserved;
            public string? Desktop;
            public string? Title;
            public uint X;
            public uint Y;
            public uint XSize;
            public uint YSize;
            public uint XCountChars;
            public uint YCountChars;
            public uint FillAttribute;
            public uint Flags;
            public ushort ShowWindow;
            public ushort Reserved2Size;
            public IntPtr Reserved2;
            public IntPtr StandardInput;
            public IntPtr StandardOutput;
            public IntPtr StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public uint ProcessId;
            public uint ThreadId;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateDesktop(
            string desktopName,
            string? device,
            IntPtr devmode,
            uint flags,
            uint desiredAccess,
            IntPtr securityAttributes);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr desktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumDesktopWindows(
            IntPtr desktop,
            EnumWindowsCallback callback,
            IntPtr parameter);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(
            IntPtr window,
            uint message,
            IntPtr wParam,
            IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(
            string applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            bool bInheritHandles,
            uint creationFlags,
            IntPtr environment,
            string? currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }

    private sealed class BusyGameOperationState : IGameOperationState
    {
        public int TryBeginCount { get; private set; }

        public IDisposable BeginOperation(Guid gameId) =>
            throw new InvalidOperationException("A busy operation must not be acquired.");

        public bool TryBeginOperation(Guid gameId, out IDisposable? operation)
        {
            TryBeginCount++;
            operation = null;
            return false;
        }

        public bool IsOperationInProgress(Guid gameId) => true;

        public bool TryBeginVerification(Guid gameId, CancellationToken cancellationToken, out IGameVerificationLease? verification)
        {
            verification = null;
            return false;
        }

        public bool TryGetVerificationVersion(Guid gameId, out long version)
        {
            version = 0;
            return false;
        }

        public bool IsVerificationVersionCurrent(Guid gameId, long version) => false;
    }

    private sealed class StubModRepository(Mod mod) : IModRepository
    {
        public Task<IReadOnlyList<Mod>> GetByGameAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Mod>>(mod.GameId == gameId ? [mod] : []);

        public Task UpsertAsync(Mod value, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected mod update.");

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected mod deletion.");
    }

    private sealed class StubUpdateTransactionRepository(ModUpdateTransaction transaction)
        : IModUpdateTransactionRepository
    {
        public Task SaveAsync(
            ModUpdateTransaction value,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected transaction update.");

        public Task<IReadOnlyList<ModUpdateTransaction>> GetPendingAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModUpdateTransaction>>([]);

        public Task<ModUpdateTransaction?> GetLatestCompletedAsync(
            Guid gameId,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ModUpdateTransaction?>(
                transaction.GameId == gameId && transaction.ModId == modId ? transaction : null);
    }
}
