using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class CoreOptimizationTests
{
    [Fact]
    public void MainWindowHasNoStartupLogoAnimationAndUsesModVirtualization()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var axamlPath = Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml");
        var axaml = File.ReadAllText(axamlPath);
        Assert.DoesNotContain("RelayLogo", axaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StartupLogo", axaml, StringComparison.OrdinalIgnoreCase);
        var modLibraryPath = Path.Combine(root, "Relay.App", "Views", "ModLibraryView.axaml");
        var modLibrary = File.Exists(modLibraryPath)
            ? File.ReadAllText(modLibraryPath)
            : File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "Relay.App", "Views", "ModLibraryView.axaml"));
        Assert.Contains("VirtualizingStackPanel", modLibrary, StringComparison.Ordinal);
    }
    [Fact]
    public async Task ModRepository_CachesRepeatedGameReadsAndInvalidatesOnUpsert()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            await InsertGameAndModsAsync(paths, gameId, 1000);
            var repository = new SqliteModRepository(paths);

            var cold = Stopwatch.StartNew();
            var coldMods = await repository.GetByGameAsync(gameId);
            cold.Stop();
            var warm = Stopwatch.StartNew();
            var warmMods = await repository.GetByGameAsync(gameId);
            warm.Stop();

            Assert.Equal(1000, coldMods.Count);
            Assert.Same(coldMods, warmMods);
            Assert.True(warm.Elapsed < TimeSpan.FromMilliseconds(100));

            var changed = warmMods[0] with { Name = "Changed" };
            await repository.UpsertAsync(changed);
            Assert.Equal("Changed", (await repository.GetByGameAsync(gameId))[0].Name);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModRepository_UpsertDoesNotSkipChangesMadeOutsideItsCache()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            await InsertGameAndModsAsync(paths, gameId, 1);
            var repository = new SqliteModRepository(paths);
            var original = Assert.Single(await repository.GetByGameAsync(gameId));
            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Mods SET Name = 'External change' WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", original.Id.ToString("D"));
            await command.ExecuteNonQueryAsync();

            await repository.UpsertAsync(original);

            command.CommandText = "SELECT Name FROM Mods WHERE Id = $id;";
            Assert.Equal(original.Name, await command.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModRepository_UnchangedUpsertPreservesSavedCheckResults()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            await InsertGameAndModsAsync(paths, gameId, 1);
            var repository = new SqliteModRepository(paths);
            var original = Assert.Single(await repository.GetByGameAsync(gameId));
            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO ModDependencyCheckResults (GameId, SourceModId, ResultsJson, CheckedAt)
                VALUES ($gameId, $modId, '[]', $checkedAt);
                """;
            command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            command.Parameters.AddWithValue("$modId", original.Id.ToString("D"));
            command.Parameters.AddWithValue("$checkedAt", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();

            await repository.UpsertAsync(original);

            command.CommandText = "SELECT COUNT(*) FROM ModDependencyCheckResults WHERE GameId = $gameId;";
            Assert.Equal(1L, await command.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModRepository_InvalidatesReadsCachedDuringPendingWrite()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            await InsertGameAndModsAsync(paths, gameId, 1);
            var repository = new SqliteModRepository(paths);
            var original = Assert.Single(await repository.GetByGameAsync(gameId));
            var cacheField = typeof(SqliteModRepository).GetField(
                "ModCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(cacheField);
            var cache = Assert.IsAssignableFrom<System.Collections.IDictionary>(cacheField.GetValue(null));
            var cacheKey = $"{Path.GetFullPath(paths.DatabasePath)}|{gameId:D}";

            await using var blocker = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await blocker.OpenAsync();
            await using var blockerTransaction = blocker.BeginTransaction();
            var pending = Task.Run(() => repository.UpsertAsync(original with { Name = "Updated" }));
            try
            {
                var timeout = Stopwatch.StartNew();
                while (cache.Contains(cacheKey) && !pending.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(3))
                    await Task.Delay(10);
                Assert.False(cache.Contains(cacheKey));
                Assert.False(pending.IsCompleted);
                Assert.Equal(original.Name, Assert.Single(await repository.GetByGameAsync(gameId)).Name);
            }
            finally
            {
                await blockerTransaction.RollbackAsync();
                await pending.WaitAsync(TimeSpan.FromSeconds(10));
            }

            Assert.Equal("Updated", Assert.Single(await repository.GetByGameAsync(gameId)).Name);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModRepository_CacheRemainsBoundedForManyFreshGames()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var repository = new SqliteModRepository(paths);
            var reads = Enumerable.Range(0, 160)
                .Select(_ => repository.GetByGameAsync(Guid.NewGuid()));
            await Task.WhenAll(reads);

            var field = typeof(SqliteModRepository).GetField(
                "ModCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(field);
            var cache = field.GetValue(null);
            Assert.NotNull(cache);
            var count = cache.GetType().GetProperty("Count")!.GetValue(cache);
            Assert.InRange(Assert.IsType<int>(count), 0, 128);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SQLiteIndexPlanUsesModGameIndex()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = paths.DatabasePath,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                EXPLAIN QUERY PLAN
                SELECT * FROM Mods WHERE GameId = 'fixture';
                """;
            await using var reader = await command.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(3));

            Assert.Contains(plan, detail =>
                detail.Contains("IX_Mods_Game", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SQLiteConnectionsUseWalBoundedTimeoutAndCache()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var initializer = new SqliteDatabaseInitializer(paths);
            await initializer.InitializeAsync();
            await initializer.InitializeAsync();
            await using var connection =
                Relay.Infrastructure.Database.SqliteConnectionFactory.Create($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();

            await using var modeCommand = connection.CreateCommand();
            modeCommand.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", Convert.ToString(
                await modeCommand.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
                ?.ToLowerInvariant());

            Assert.Equal(5, connection.DefaultTimeout);

            await using var cacheCommand = connection.CreateCommand();
            cacheCommand.CommandText = "PRAGMA cache_size;";
            var cacheSize = Math.Abs((long)Convert.ToInt32(await cacheCommand.ExecuteScalarAsync()));
            Assert.InRange(cacheSize, 1, 2_000);

            await using var integrityCommand = connection.CreateCommand();
            integrityCommand.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", Convert.ToString(await integrityCommand.ExecuteScalarAsync()));

            await using var foreignKeysCommand = connection.CreateCommand();
            foreignKeysCommand.CommandText = "PRAGMA foreign_key_check;";
            await using var foreignKeysReader = await foreignKeysCommand.ExecuteReaderAsync();
            Assert.False(await foreignKeysReader.ReadAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SQLiteWalAllowsReadersDuringAnUncommittedWrite()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            await using var writer = SqliteConnectionFactory.Create($"Data Source={paths.DatabasePath}");
            await writer.OpenAsync();
            await using var setup = writer.CreateCommand();
            setup.CommandText = "CREATE TABLE WalFixture (Value INTEGER NOT NULL); INSERT INTO WalFixture VALUES (1);";
            await setup.ExecuteNonQueryAsync();

            await using var transaction = (SqliteTransaction)await writer.BeginTransactionAsync();
            await using var update = writer.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE WalFixture SET Value = 2;";
            await update.ExecuteNonQueryAsync();

            await using var reader = SqliteConnectionFactory.Create($"Data Source={paths.DatabasePath}");
            await reader.OpenAsync();
            await using var read = reader.CreateCommand();
            read.CommandText = "SELECT Value FROM WalFixture;";
            Assert.Equal(1L, await read.ExecuteScalarAsync());
            await transaction.CommitAsync();
            Assert.Equal(2L, await read.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SQLiteInitializerBacksUpExistingDatabasesBeforeSchemaMigration()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            await CreateLegacyDatabaseAsync(paths.DatabasePath);
            await CreateLegacyDatabaseAsync(paths.ShieldDatabasePath);

            var initializer = new SqliteDatabaseInitializer(paths);
            await initializer.InitializeAsync();
            var backupFiles = Directory.GetFiles(
                Path.Combine(paths.BackupsDirectory, "Database"), "*.db");

            Assert.Equal(2, backupFiles.Length);
            foreach (var backupPath in backupFiles)
            {
                await using var backup = new SqliteConnection(
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = backupPath,
                        Mode = SqliteOpenMode.ReadOnly
                    }.ToString());
                await backup.OpenAsync();
                await using var integrity = backup.CreateCommand();
                integrity.CommandText = "PRAGMA integrity_check;";
                Assert.Equal("ok", Convert.ToString(await integrity.ExecuteScalarAsync()));
                await using var value = backup.CreateCommand();
                value.CommandText = "SELECT Value FROM MigrationFixture;";
                Assert.Equal("preserved", Convert.ToString(await value.ExecuteScalarAsync()));
            }

            await initializer.InitializeAsync();
            Assert.Equal(2, Directory.GetFiles(
                Path.Combine(paths.BackupsDirectory, "Database"), "*.db").Length);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CreateLegacyDatabaseAsync(string databasePath)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE MigrationFixture (Value TEXT NOT NULL);
            INSERT INTO MigrationFixture (Value) VALUES ('preserved');
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertGameAndModsAsync(
        AppDataPaths paths,
        Guid gameId,
        int count)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var gameCommand = connection.CreateCommand();
        gameCommand.Transaction = (SqliteTransaction)transaction;
        gameCommand.CommandText = """
            INSERT INTO Games (Id, Name, InstallPath, AddedAt)
            VALUES ($id, 'Fixture', $path, $addedAt);
            """;
        gameCommand.Parameters.AddWithValue("$id", gameId.ToString("D"));
        gameCommand.Parameters.AddWithValue("$path", Path.Combine(paths.RootDirectory, "fixture"));
        gameCommand.Parameters.AddWithValue("$addedAt", DateTimeOffset.UtcNow.ToString("O"));
        await gameCommand.ExecuteNonQueryAsync();

        for (var index = 0; index < count; index++)
        {
            await using var modCommand = connection.CreateCommand();
            modCommand.Transaction = (SqliteTransaction)transaction;
            modCommand.CommandText = """
                INSERT INTO Mods (
                    Id, GameId, Name, AddedAt,
                    ArchiveSize, Format, ModType, Status,
                    CopiedFilesJson, BackupFilesJson, DeploymentFilesJson, DeploymentMethod)
                VALUES ($id, $gameId, $name, $addedAt, 0, 'ZIP', 'Nierozpoznany', 'NIEZAINSTALOWANY',
                        '[]', '[]', '[]', 'Nieznana');
                """;
            modCommand.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            modCommand.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            modCommand.Parameters.AddWithValue("$name", $"Mod {index}");
            modCommand.Parameters.AddWithValue("$addedAt", DateTimeOffset.UtcNow.ToString("O"));
            await modCommand.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"relay-core-opt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
