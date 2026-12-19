using Xunit;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Logging;
using Relay.Infrastructure.Storage;
using System.Net;
using System.Text;
using System.IO.Compression;
using System.Text.Json;
using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Diagnostics;

namespace Relay.Tests.Infrastructure;

public sealed class InfrastructureTests
{
    [Fact]
    public async Task BagActivationSurvivesServiceRestartAndDeactivationRestoresOriginalState()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();

            var gameDirectory = Path.Combine(root, "synthetic-game");
            Directory.CreateDirectory(gameDirectory);
            var originalGameFile = Path.Combine(gameDirectory, "game.pck");
            await File.WriteAllBytesAsync(originalGameFile, "synthetic original game content"u8.ToArray());
            string originalGameHash;
            await using (var originalStream = File.OpenRead(originalGameFile))
            {
                var originalGameSha256 = await SHA256.HashDataAsync(originalStream);
                originalGameHash = Convert.ToHexString(originalGameSha256);
            }

            var games = new SqliteGameRepository(paths);
            var game = new Game
            {
                Name = "Bag restart fixture",
                InstallPath = gameDirectory,
                EngineStatus = "GE"
            };
            await games.UpsertAsync(game);

            var pakDirectory = Path.Combine(gameDirectory, "Content", "Paks", "~mods");
            Directory.CreateDirectory(pakDirectory);
            var archive = Path.Combine(root, "synthetic-mod.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                await using var stream = zip.CreateEntry("fixture.pak").Open();
                await stream.WriteAsync("test synthetic mod"u8.ToArray());
            }
            var modRepository = new SqliteModRepository(paths);
            var warehouse = new ModWarehouseService(paths);
            var firstShield = new FakeRelayShield(actualHashes: true);
            var firstRunning = new FakeRunningGameDetector(false);
            var firstLibrary = new ModLibraryService(
                paths,
                warehouse,
                firstShield,
                gameRepository: games,
                runningGameDetector: firstRunning,
                shieldResults: new ModShieldResults(paths));
            var imported = await firstLibrary.ImportAsync(
                game.Id,
                game.Name,
                gameDirectory,
                archive);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = game.Id,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = "WYŁĄCZONY",
                Identity = imported.Identity
            };
            await modRepository.UpsertAsync(mod);

            var firstOperations = new GameOperationState();
            var firstShieldResults = new ModShieldResults(paths);
            var firstConfiguration = new ModConfigurationService(
                paths,
                games,
                modRepository,
                firstLibrary,
                firstShieldResults,
                new FakeRunningGameDetector(false),
                firstOperations);
            var firstBagRepository = new SqliteBagRepository(paths);
            var firstBags = new BagService(
                firstBagRepository,
                modRepository,
                configuration: firstConfiguration,
                shieldResults: firstShieldResults,
                relayShield: firstShield,
                gameOperations: firstOperations);
            var bag = await firstBags.CreateAsync(
                game.Id,
                "Restart fixture BAG",
                [new BagModSelection { ModId = mod.Id, IsActive = true }]);

            var activation = await firstBags.ActivateAsync(game.Id, bag.Id);
            Assert.True(activation.Success, activation.ErrorMessage);
            Assert.Equal(
                "AKTYWNY",
                Assert.Single(await modRepository.GetByGameAsync(game.Id)).Status);
            Assert.True(Assert.Single(await firstBags.GetByGameAsync(game.Id)).IsActive);

            var restartedModRepository = new SqliteModRepository(paths);
            var restartedGames = new SqliteGameRepository(paths);
            var restartedOperations = new GameOperationState();
            var restartedLibrary = new ConfigurationTestModLibraryService();
            var restartedShieldResults = new ModShieldResults(paths);
            var restartedRelayShield = new FakeRelayShield(actualHashes: true);
            var restartedConfiguration = new ModConfigurationService(
                paths,
                restartedGames,
                restartedModRepository,
                restartedLibrary,
                restartedShieldResults,
                new FakeRunningGameDetector(false),
                restartedOperations);
            var restartedBagRepository = new SqliteBagRepository(paths);
            var restartedBags = new BagService(
                restartedBagRepository,
                restartedModRepository,
                configuration: restartedConfiguration,
                shieldResults: restartedShieldResults,
                relayShield: restartedRelayShield,
                gameOperations: restartedOperations);

            var persistedBag = Assert.Single(
                await restartedBags.GetByGameAsync(game.Id),
                candidate => candidate.IsActive);
            Assert.Equal(bag.Id, persistedBag.Id);
            Assert.Equal(
                "AKTYWNY",
                Assert.Single(await restartedModRepository.GetByGameAsync(game.Id)).Status);

            var deactivation = await restartedBags.DeactivateAsync(game.Id);
            Assert.True(deactivation.Success, deactivation.ErrorMessage);
            Assert.Equal(
                "WYŁĄCZONY",
                Assert.Single(await restartedModRepository.GetByGameAsync(game.Id)).Status);
            Assert.Null((await restartedBagRepository.GetSwitchStateAsync(game.Id))?.ActiveBagId);

            var actualGameBytes = await File.ReadAllBytesAsync(originalGameFile);
            Assert.Equal(
                originalGameHash,
                Convert.ToHexString(SHA256.HashData(actualGameBytes)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagDeactivationRestoresDisabledModAndWithdrawsItsDeployedFile()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Path.Combine(root, "game");
            var pakDirectory = Path.Combine(gameDirectory, "Content", "Paks", "~mods");
            Directory.CreateDirectory(pakDirectory);
            var game = new Game { Name = "Fixture", InstallPath = gameDirectory, EngineName = "UE" };
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var mods = new SqliteModRepository(paths);
            var warehouse = new ModWarehouseService(paths);
            var shield = new FakeRelayShield(actualHashes: true);
            var shieldResults = new ModShieldResults(paths);
            var running = new FakeRunningGameDetector(false);
            var library = new ModLibraryService(paths, warehouse, shield,
                gameRepository: games, runningGameDetector: running, shieldResults: shieldResults);
            var archive = Path.Combine(root, "mod.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                await using var stream = zip.CreateEntry("fixture.pak").Open();
                await stream.WriteAsync("test package"u8.ToArray());
            }
            var imported = await library.ImportAsync(game.Id, game.Name, gameDirectory, archive);
            var mod = new Mod
            {
                Id = imported.ModId, GameId = game.Id, Name = imported.Name,
                ArchivePath = imported.ArchivePath, ArchiveSize = imported.ArchiveSize,
                Format = imported.Format, ModType = imported.ModType,
                Status = "WYŁĄCZONY", Identity = imported.Identity
            };
            await mods.UpsertAsync(mod);
            await shieldResults.RecordAsync(mod, imported.ArchiveScan!, imported.ExtractedScan);
            var operations = new GameOperationState();
            var configuration = new ModConfigurationService(
                paths, games, mods, library, shieldResults, running, operations);
            var bagRepository = new SqliteBagRepository(paths);
            var bags = new BagService(
                bagRepository, mods, configuration: configuration, gameOperations: operations);
            var bag = await bags.CreateAsync(game.Id, "BAG",
                [new BagModSelection { ModId = mod.Id, IsActive = true }]);

            var activation = await bags.ActivateAsync(game.Id, bag.Id);

            Assert.True(activation.Success, activation.ErrorMessage);
            var deployedPath = Path.Combine(pakDirectory, "fixture.pak");
            Assert.True(File.Exists(deployedPath));
            Assert.Equal("test package", await File.ReadAllTextAsync(deployedPath));
            Assert.Equal("AKTYWNY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);

            var restarted = new BagService(new SqliteBagRepository(paths),
                new SqliteModRepository(paths), configuration: configuration, gameOperations: operations);
            var deactivation = await restarted.DeactivateAsync(game.Id);

            Assert.True(deactivation.Success, deactivation.ErrorMessage);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
            Assert.False(File.Exists(deployedPath));
            Assert.False(Assert.Single(await restarted.GetByGameAsync(game.Id)).IsActive);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModConfiguration_RestoresPerGameStateAndPersistsVersion()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Configuration fixture", InstallPath = root };
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var firstArchive = Path.Combine(root, "first.zip");
            var secondArchive = Path.Combine(root, "second.zip");
            await File.WriteAllTextAsync(firstArchive, "first archive");
            await File.WriteAllTextAsync(secondArchive, "second archive");
            var first = new Mod
            {
                GameId = game.Id,
                Name = "A mod",
                Version = "1.2",
                ArchivePath = firstArchive,
                Status = "AKTYWNY"
            };
            var second = new Mod
            {
                GameId = game.Id,
                Name = "B mod",
                Version = "2.0",
                ArchivePath = secondArchive,
                Status = "WYŁĄCZONY"
            };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);
            var shieldResults = new ModShieldResults(paths);
            await shieldResults.RecordAsync(first, ScanResult(firstArchive, "CLEAN"), null);
            await shieldResults.RecordAsync(second, ScanResult(secondArchive, "CLEAN"), null);

            var library = new ConfigurationTestModLibraryService();
            var gameOperations = new GameOperationState();
            var service = new ModConfigurationService(
                paths,
                games,
                repository,
                library,
                shieldResults,
                new FakeRunningGameDetector(false),
                gameOperations);
            var snapshot = await service.SaveAsync(game.Id);

            Assert.Single(await service.GetAllAsync(game.Id));
            Assert.Empty(await service.GetAllAsync(Guid.NewGuid()));
            Assert.NotEqual(default, snapshot.CreatedAt);
            Assert.All(
                Directory.EnumerateFiles(paths.RestoreDirectory, "*", SearchOption.AllDirectories),
                file => Assert.Equal(".json", Path.GetExtension(file)));
            Assert.Equal(new[] { "1.2", "2.0" },
                (await repository.GetByGameAsync(game.Id)).Select(mod => mod.Version));
            Assert.Equal(new[] { true, false }, snapshot.Mods.Select(item => item.IsActive));
            Assert.All(snapshot.Mods, item => Assert.False(string.IsNullOrWhiteSpace(item.ArchiveSha256)));

            await repository.UpsertAsync(first with { Status = "WYŁĄCZONY" });
            await repository.UpsertAsync(second with { Status = "AKTYWNY" });
            var result = await service.RestoreAsync(game.Id, snapshot.Id);

            Assert.True(result.Success, result.ErrorMessage);
            var restored = await repository.GetByGameAsync(game.Id);
            Assert.Equal("AKTYWNY", restored.Single(mod => mod.Id == first.Id).Status);
            Assert.Equal("WYŁĄCZONY", restored.Single(mod => mod.Id == second.Id).Status);
            Assert.Equal(2, result.UpdatedMods.Count);

            await repository.UpsertAsync(first with { Status = "WYŁĄCZONY" });
            await repository.UpsertAsync(second with { Status = "AKTYWNY" });
            ModConfigurationRestoreResult nestedRestore;
            using (gameOperations.BeginOperation(game.Id))
                nestedRestore = await service.RestoreWithinOperationAsync(game.Id, snapshot.Id);

            Assert.True(nestedRestore.Success, nestedRestore.ErrorMessage);
            restored = await repository.GetByGameAsync(game.Id);
            Assert.Equal("AKTYWNY", restored.Single(mod => mod.Id == first.Id).Status);
            Assert.Equal("WYŁĄCZONY", restored.Single(mod => mod.Id == second.Id).Status);
            Assert.Empty(await service.GetAllAsync(Guid.NewGuid()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModConfiguration_ActivatesManagedLoaderBeforeUnityMods()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Unity restore fixture", InstallPath = root };
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var loaderArchive = Path.Combine(root, "loader.zip");
            var pluginArchive = Path.Combine(root, "plugin.zip");
            await File.WriteAllTextAsync(loaderArchive, "loader");
            await File.WriteAllTextAsync(pluginArchive, "plugin");
            var loader = new Mod
            {
                GameId = game.Id,
                Name = "BepInEx (Relay)",
                ArchivePath = loaderArchive,
                ModType = "Relay Managed Loader: BepInEx",
                Status = "AKTYWNY"
            };
            var plugin = new Mod
            {
                GameId = game.Id,
                Name = "A plugin",
                ArchivePath = pluginArchive,
                ModType = "BepInEx Mod",
                Status = "AKTYWNY"
            };
            await repository.UpsertAsync(loader);
            await repository.UpsertAsync(plugin);
            var shieldResults = new ModShieldResults(paths);
            await shieldResults.RecordAsync(loader, ScanResult(loaderArchive, "CLEAN"), null);
            await shieldResults.RecordAsync(plugin, ScanResult(pluginArchive, "CLEAN"), null);
            var library = new ConfigurationTestModLibraryService();
            var service = new ModConfigurationService(
                paths,
                games,
                repository,
                library,
                shieldResults,
                new FakeRunningGameDetector(false),
                new GameOperationState());
            var snapshot = await service.SaveAsync(game.Id);
            await repository.UpsertAsync(loader with { Status = "WYŁĄCZONY" });
            await repository.UpsertAsync(plugin with { Status = "WYŁĄCZONY" });

            var result = await service.RestoreAsync(game.Id, snapshot.Id);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(
                new[] { loader.Id, plugin.Id },
                library.Transitions.Select(transition => transition.ModId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModConfiguration_RollsBackEarlierTransitionsWhenRestoreFails()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Rollback fixture", InstallPath = root };
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var firstArchive = Path.Combine(root, "first.zip");
            var secondArchive = Path.Combine(root, "second.zip");
            await File.WriteAllTextAsync(firstArchive, "first archive");
            await File.WriteAllTextAsync(secondArchive, "second archive");
            var first = new Mod
            {
                GameId = game.Id,
                Name = "A mod",
                ArchivePath = firstArchive,
                Status = "AKTYWNY"
            };
            var second = new Mod
            {
                GameId = game.Id,
                Name = "B mod",
                ArchivePath = secondArchive,
                Status = "AKTYWNY"
            };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);
            var shieldResults = new ModShieldResults(paths);
            await shieldResults.RecordAsync(first, ScanResult(firstArchive, "CLEAN"), null);
            await shieldResults.RecordAsync(second, ScanResult(secondArchive, "CLEAN"), null);

            var library = new ConfigurationTestModLibraryService(second.Id);
            var service = new ModConfigurationService(
                paths,
                games,
                repository,
                library,
                shieldResults,
                new FakeRunningGameDetector(false),
                new GameOperationState());
            var snapshot = await service.SaveAsync(game.Id);
            await repository.UpsertAsync(first with { Status = "WYŁĄCZONY" });
            await repository.UpsertAsync(second with { Status = "WYŁĄCZONY" });

            var result = await service.RestoreAsync(game.Id, snapshot.Id);

            Assert.False(result.Success);
            Assert.True(result.RollbackCompleted);
            Assert.Contains("instalacji", result.ErrorMessage);
            var restored = await repository.GetByGameAsync(game.Id);
            Assert.All(restored, mod => Assert.Equal("WYŁĄCZONY", mod.Status));
            Assert.Contains(library.Transitions, transition =>
                transition.ModId == first.Id && transition.Status == "WYŁĄCZONY");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModConfiguration_RejectsChangedArchiveBeforeAnyTransition()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Integrity fixture", InstallPath = root };
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "original");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Fixture mod",
                ArchivePath = archive,
                Status = "WYŁĄCZONY"
            };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var shieldResults = new ModShieldResults(paths);
            await shieldResults.RecordAsync(mod, ScanResult(archive, "CLEAN"), null);
            var library = new ConfigurationTestModLibraryService();
            var service = new ModConfigurationService(
                paths,
                games,
                repository,
                library,
                shieldResults,
                new FakeRunningGameDetector(false),
                new GameOperationState());
            var snapshot = await service.SaveAsync(game.Id);
            await File.WriteAllTextAsync(archive, "changed");

            var result = await service.RestoreAsync(game.Id, snapshot.Id);

            Assert.False(result.Success);
            Assert.Contains("Archiwum moda", result.ErrorMessage);
            Assert.Empty(library.Transitions);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await repository.GetByGameAsync(game.Id)).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModShieldResults_PersistPerGameAndInvalidateChangedArchives()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameA = Guid.NewGuid();
            var gameB = Guid.NewGuid();
            var firstPath = Path.Combine(root, "first.zip");
            var secondPath = Path.Combine(root, "second.zip");
            await File.WriteAllTextAsync(firstPath, "clean");
            await File.WriteAllTextAsync(secondPath, "threat");
            var first = new Mod { GameId = gameA, Name = "First", ArchivePath = firstPath };
            var second = new Mod { GameId = gameA, Name = "Second", ArchivePath = secondPath };
            var otherGame = new Mod { GameId = gameB, Name = "Other", ArchivePath = firstPath };
            var results = new ModShieldResults(paths);

            Assert.Null((await results.GetSummaryAsync(gameA, [first])).Percent);
            await results.RecordAsync(first, ScanResult(firstPath, "CLEAN"), null);
            await results.RecordAsync(second, ScanResult(secondPath, "THREAT_FOUND"), null);
            Assert.Equal(100, (await new ModShieldResults(paths).GetSummaryAsync(gameA, [first])).Percent);
            var mixed = await results.GetSummaryAsync(gameA, [first, second]);
            Assert.Equal(50, mixed.Percent);
            Assert.Equal(1, mixed.Threats);
            Assert.Null((await results.GetSummaryAsync(gameB, [otherGame])).Percent);

            var unscanned = new Mod { GameId = gameA, Name = "New" };
            var partial = await results.GetSummaryAsync(gameA, [first, unscanned]);
            Assert.Equal(50, partial.Percent);
            Assert.Equal(1, partial.Unverified);

            await File.WriteAllTextAsync(firstPath, "other");
            Assert.Null((await results.GetSummaryAsync(gameA, [first])).Percent);
            await File.WriteAllTextAsync(firstPath, "clean");
            Assert.Null((await results.GetSummaryAsync(gameA, [first])).Percent);
            Assert.Equal(0, (await results.GetSummaryAsync(gameA, [second])).Percent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModShieldResults_RequireScannedAndUnchangedWorkFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var archive = Path.Combine(root, "mod.zip");
            var work = Path.Combine(root, "_work");
            Directory.CreateDirectory(work);
            var file = Path.Combine(work, "content.pak");
            await File.WriteAllTextAsync(archive, "archive");
            await File.WriteAllTextAsync(file, "file");
            var mod = new Mod { GameId = Guid.NewGuid(), Name = "Fixture", ArchivePath = archive };
            var results = new ModShieldResults(paths);

            await results.RecordAsync(mod, ScanResult(archive, "CLEAN"), null);
            Assert.Null((await results.GetSummaryAsync(mod.GameId, [mod])).Percent);
            var name = Encoding.UTF8.GetBytes("content.pak");
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, name.Length);
            var hash = SHA256.HashData(length.Concat(name).Concat(SHA256.HashData("file"u8)).ToArray());
            var workScan = ScanResult(archive, "CLEAN") with
            {
                TargetPath = work,
                Sha256 = Convert.ToHexString(hash).ToLowerInvariant()
            };
            await results.RecordAsync(mod, ScanResult(archive, "CLEAN"), workScan);
            Assert.Equal(100, (await results.GetSummaryAsync(mod.GameId, [mod])).Percent);
            await File.WriteAllTextAsync(file, "edit");
            Assert.Null((await results.GetSummaryAsync(mod.GameId, [mod])).Percent);
            File.Delete(file);
            await results.RecordAsync(mod, ScanResult(archive, "CLEAN"), workScan);
            Assert.Null((await results.GetSummaryAsync(mod.GameId, [mod])).Percent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModShieldResults_MigrateMatchingLegacyArchiveHistory()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Legacy Game", InstallPath = root };
            var mod = new Mod { GameId = game.Id, Name = "Legacy" };
            var folder = new ModWarehouseService(paths).EnsureModFolder(game, mod);
            var archive = Path.Combine(folder, "legacy.zip");
            await File.WriteAllTextAsync(archive, "legacy");
            mod = mod with { ArchivePath = archive };
            var scan = ScanResult(archive, "CLEAN");
            await using (var connection = new SqliteConnection($"Data Source={paths.ShieldDatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO RelayShieldScans
                        (Id, TargetPath, TargetName, Status, ExitCode, Output, Sha256, Size,
                         DetectedThreatsJson, WasQuarantined, ThreatCount, ScannedAt)
                    VALUES ($id, $path, 'legacy.zip', 'CLEAN', 0, '', $hash, 6, '[]', 0, 0, $time);
                    """;
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$path", archive);
                command.Parameters.AddWithValue("$hash", scan.Sha256);
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            Assert.Equal(100, (await new ModShieldResults(paths).GetSummaryAsync(mod.GameId, [mod])).Percent);
            await File.WriteAllTextAsync(archive, "edited");
            Assert.Null((await new ModShieldResults(paths).GetSummaryAsync(mod.GameId, [mod])).Percent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_StagedDeletionCanRestoreOrCommitTheSelectedArchiveOnly()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var warehouse = new ModWarehouseService(new AppDataPaths(root));
            var game = new Game { Name = "Warehouse transaction fixture", InstallPath = root };
            var selected = new Mod { GameId = game.Id, Name = "Selected archive" };
            var other = new Mod { GameId = game.Id, Name = "Other archive" };
            var selectedFolder = warehouse.EnsureModFolder(game, selected);
            var otherFolder = warehouse.EnsureModFolder(game, other);
            var selectedArchive = Path.Combine(selectedFolder, "selected.zip");
            var otherArchive = Path.Combine(otherFolder, "other.zip");
            await File.WriteAllTextAsync(selectedArchive, "selected");
            await File.WriteAllTextAsync(otherArchive, "other");

            var stagedForRestore = warehouse.StageDeleteMod(game, selected);
            Assert.NotNull(stagedForRestore);
            Assert.False(Directory.Exists(selectedFolder));
            Assert.True(File.Exists(Path.Combine(stagedForRestore.StagedPath, "selected.zip")));

            warehouse.RestoreStagedModDeletion(stagedForRestore);
            Assert.Equal("selected", await File.ReadAllTextAsync(selectedArchive));

            var stagedForCommit = warehouse.StageDeleteMod(game, selected);
            Assert.NotNull(stagedForCommit);
            warehouse.CommitStagedModDeletion(stagedForCommit);
            Assert.False(Directory.Exists(selectedFolder));
            Assert.True(File.Exists(otherArchive));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ModWarehouse_DoesNotOverwriteUnverifiedExistingFolderManifest(bool gameFolder, bool corruptManifest)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var warehouse = new ModWarehouseService(new AppDataPaths(root));
            var game = new Game { Name = "Warehouse safety", InstallPath = root };
            var mod = new Mod { GameId = game.Id, Name = "Selected archive" };
            var folder = gameFolder
                ? warehouse.EnsureGameFolder(game)
                : warehouse.EnsureModFolder(game, mod);
            var manifest = Path.Combine(folder, ".relay-manifest.json");
            if (corruptManifest)
                File.WriteAllText(manifest, "{invalid");
            else
                File.Delete(manifest);
            var preserved = Path.Combine(folder, "preserved.dat");
            File.WriteAllText(preserved, "original");

            Assert.Throws<IOException>(() =>
            {
                if (gameFolder)
                    warehouse.EnsureGameFolder(game);
                else
                    warehouse.EnsureModFolder(game, mod);
            });
            Assert.Equal(corruptManifest, File.Exists(manifest));
            if (corruptManifest)
                Assert.Equal("{invalid", File.ReadAllText(manifest));
            Assert.Equal("original", File.ReadAllText(preserved));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ModWarehouse_RejectsDuplicateFolderIdentities(bool gameFolder)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var warehouse = new ModWarehouseService(new AppDataPaths(root));
            var game = new Game { Name = "Warehouse safety", InstallPath = root };
            var mod = new Mod { GameId = game.Id, Name = "Selected archive" };
            var original = gameFolder
                ? warehouse.EnsureGameFolder(game)
                : warehouse.EnsureModFolder(game, mod);
            var duplicate = Path.Combine(Path.GetDirectoryName(original)!, "duplicate");
            Directory.CreateDirectory(duplicate);
            var originalManifest = Path.Combine(original, ".relay-manifest.json");
            var duplicateManifest = Path.Combine(duplicate, ".relay-manifest.json");
            File.Copy(originalManifest, duplicateManifest);
            var manifestContents = File.ReadAllText(originalManifest);

            var error = Assert.Throws<InvalidDataException>(() =>
            {
                if (gameFolder)
                    warehouse.EnsureGameFolder(game);
                else
                    warehouse.StageDeleteMod(game, mod);
            });

            Assert.Contains("więcej niż jeden", error.Message);
            Assert.Equal(manifestContents, File.ReadAllText(originalManifest));
            Assert.Equal(manifestContents, File.ReadAllText(duplicateManifest));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShieldHistory_ScopedResultsCannotLeakBetweenGames()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var archive = Path.Combine(root, "shared.zip");
            await File.WriteAllTextAsync(archive, "shared");
            var first = new Mod { GameId = Guid.NewGuid(), Name = "First", ArchivePath = archive };
            var second = new Mod { GameId = Guid.NewGuid(), Name = "Second", ArchivePath = archive };
            await using (var connection = new SqliteConnection($"Data Source={paths.ShieldDatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO RelayShieldScans
                        (Id, TargetPath, TargetName, Status, ExitCode, Output, Sha256, Size,
                         DetectedThreatsJson, WasQuarantined, ThreatCount, ScannedAt, GameId, ModId)
                    VALUES ($id, $path, 'shared.zip', 'CLEAN', 0, '', $hash, 6, '[]', 0, 0, $time, $game, $mod);
                    """;
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$path", archive);
                command.Parameters.AddWithValue("$hash", ScanResult(archive, "CLEAN").Sha256);
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                command.Parameters.AddWithValue("$game", first.GameId.ToString("D"));
                command.Parameters.AddWithValue("$mod", first.Id.ToString("D"));
                await command.ExecuteNonQueryAsync();
            }
            var history = Assert.Single(await new RelayShieldService(paths).GetHistoryAsync());
            Assert.Equal(first.GameId, history.GameId);
            Assert.Equal(first.Id, history.ModId);
            var results = new ModShieldResults(paths);
            Assert.Null((await results.GetSummaryAsync(second.GameId, [second])).Percent);
            Assert.Equal(100, (await results.GetSummaryAsync(first.GameId, [first])).Percent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static RelayShieldScanResult ScanResult(string path, string status) => new()
    {
        TargetPath = path,
        TargetName = Path.GetFileName(path),
        Status = status,
        ExitCode = status == "CLEAN" ? 0 : 2,
        Output = status,
        Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()
    };

    [Fact]
    public async Task SafeScan_PersistsResultsAndScansWorkingFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "fixture.zip");
            var work = Path.Combine(root, "_work");
            Directory.CreateDirectory(work);
            await File.WriteAllTextAsync(archive, "archive");
            await File.WriteAllTextAsync(Path.Combine(work, "content.pak"), "content");
            var mod = new Mod { GameId = game.Id, Name = "Fixture", ArchivePath = archive };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var results = new ModShieldResults(paths);
            var shield = new FakeRelayShield(actualHashes: true, workStatus: "THREAT_FOUND");
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var safeScan = new SafeScanService(
                paths, repository, library, shield, results, gameOperations: new GameOperationState());

            var threatened = await safeScan.ScanAsync(game, [mod]);
            Assert.Equal(1, threatened.Threats);
            var threatSummary = await results.GetSummaryAsync(game.Id, [mod]);
            Assert.Equal(0, threatSummary.Percent);
            Assert.Equal(1, threatSummary.Threats);

            var cleanShield = new FakeRelayShield(actualHashes: true);
            var cleanScan = new SafeScanService(
                paths, repository, library, cleanShield, results, gameOperations: new GameOperationState());
            var clean = await cleanScan.ScanAsync(game, [mod]);
            Assert.Equal(1, clean.Clean);
            Assert.Equal(100, (await new ModShieldResults(paths).GetSummaryAsync(game.Id, [mod])).Percent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task SafeScan_ReportsFailedRestoreAndRetainsIncompleteRecovery(bool? rollbackCompleted)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "fixture.zip");
            await File.WriteAllTextAsync(archive, "benign fixture");
            var mod = new Mod { GameId = game.Id, Name = "Fixture", ArchivePath = archive, Status = "AKTYWNY" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var shield = new FakeRelayShield(actualHashes: true);
            var library = new ConfigurationTestModLibraryService(mod.Id, rollbackCompleted);
            var safeScan = new SafeScanService(
                paths, repository, library, shield, gameOperations: new GameOperationState());

            var result = await safeScan.ScanAsync(game, [mod]);

            Assert.Equal(1, result.Clean);
            Assert.Equal(1, result.Errors);
            Assert.Empty(result.RestoredModIds);
            Assert.Contains("Symulowany błąd", Assert.Single(result.UpdatedMods).ErrorMessage);
            Assert.Equal(rollbackCompleted != true, await safeScan.HasPendingRecoveryAsync(game.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScan_InterruptedRestoreRequiresInvestigationBeforeRetry()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "fixture.zip");
            await File.WriteAllTextAsync(archive, "benign fixture");
            var mod = new Mod { GameId = game.Id, Name = "Fixture", ArchivePath = archive, Status = "AKTYWNY" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var library = new ConfigurationTestModLibraryService { ThrowOnInstall = true };
            var safeScan = new SafeScanService(
                paths, repository, library, new FakeRelayShield(actualHashes: true),
                gameOperations: new GameOperationState());

            await Assert.ThrowsAsync<IOException>(() => safeScan.ScanAsync(game, [mod]));
            Assert.True(await safeScan.HasPendingRecoveryAsync(game.Id));
            library.ThrowOnInstall = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => safeScan.RecoverInterruptedSessionsAsync());
            Assert.True(await safeScan.HasPendingRecoveryAsync(game.Id));
            Assert.DoesNotContain(library.Transitions, transition => transition.Status == "AKTYWNY");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScan_DoesNotAcceptContentChangedDuringScan()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "fixture.zip");
            await File.WriteAllTextAsync(archive, "original");
            var mod = new Mod { GameId = game.Id, Name = "Fixture", ArchivePath = archive };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var shield = new FakeRelayShield(actualHashes: true,
                afterScan: path => File.WriteAllText(path, "modified"));
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var results = new ModShieldResults(paths);
            var result = await new SafeScanService(
                    paths, repository, library, shield, results, gameOperations: new GameOperationState())
                .ScanAsync(game, [mod]);
            Assert.Equal(0, result.Clean);
            Assert.Equal(1, result.Errors);
            Assert.Null((await results.GetSummaryAsync(game.Id, [mod])).Percent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScan_DoesNotScanWhenAnUnchangedDeploymentCannotBeWithdrawn()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var destination = Path.Combine(root, "existing-mod.zip");
            await File.WriteAllTextAsync(destination, "original");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Fixture",
                Status = "AKTYWNY",
                DeploymentFilesJson = JsonSerializer.Serialize(new[]
                {
                    new ModDeploymentFile { DestinationPath = destination, Method = "UNCHANGED" }
                })
            };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var shield = new FakeRelayShield();
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var safeScan = new SafeScanService(
                paths, repository, library, shield, gameOperations: new GameOperationState());

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => safeScan.ScanAsync(game, [mod]));
            Assert.Contains("istniejącego wcześniej pliku", error.Message);
            Assert.Equal(0, shield.ScanCalls);
            Assert.Equal("original", await File.ReadAllTextAsync(destination));
            Assert.True(await safeScan.HasPendingRecoveryAsync(game.Id));
            Assert.Equal("OSTRZEŻENIE", Assert.Single(await repository.GetByGameAsync(game.Id)).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScanRecovery_AddsRestoreProgressWithoutChangingLegacySession()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            var sessionId = Guid.NewGuid();
            var gameId = Guid.NewGuid();
            var activeIds = JsonSerializer.Serialize(new[] { Guid.NewGuid().ToString("D") });
            await using (var connection = new SqliteConnection(
                             $"Data Source={paths.ShieldDatabasePath};Mode=ReadWriteCreate"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE SafeScanSessions (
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
                    VALUES ($id, $game, $path, $active, '[]', '[]', 'RESTORE_IN_PROGRESS', $time);
                    """;
                command.Parameters.AddWithValue("$id", sessionId.ToString("D"));
                command.Parameters.AddWithValue("$game", gameId.ToString("D"));
                command.Parameters.AddWithValue("$path", root);
                command.Parameters.AddWithValue("$active", activeIds);
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            var safeScan = new SafeScanService(
                paths,
                new SqliteModRepository(paths),
                new ModLibraryService(paths),
                new FakeRelayShield(),
                gameOperations: new GameOperationState());
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => safeScan.RecoverInterruptedSessionsAsync());

            await using var verify = new SqliteConnection(
                $"Data Source={paths.ShieldDatabasePath};Mode=ReadOnly");
            await verify.OpenAsync();
            await using var state = verify.CreateCommand();
            state.CommandText = """
                SELECT State, ActiveModIdsJson, RestoredModIdsJson
                FROM SafeScanSessions
                WHERE Id = $id;
                """;
            state.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            await using var reader = await state.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("RESTORE_IN_PROGRESS", reader.GetString(0));
            Assert.Equal(activeIds, reader.GetString(1));
            Assert.Equal("[]", reader.GetString(2));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScanRecovery_DoesNotRestoreChangedContent()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "fixture.zip");
            await File.WriteAllTextAsync(archive, "original");
            var mod = new Mod { GameId = game.Id, Name = "Fixture", ArchivePath = archive, Status = "WYŁĄCZONY" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var shield = new FakeRelayShield(actualHashes: true);
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var results = new ModShieldResults(paths);
            var safeScan = new SafeScanService(
                paths, repository, library, shield, results, gameOperations: new GameOperationState());
            await safeScan.ScanAsync(game, []);
            await results.RecordAsync(mod, ScanResult(archive, "CLEAN"), null);
            await File.WriteAllTextAsync(archive, "modified");
            await using (var connection = new SqliteConnection($"Data Source={paths.ShieldDatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO SafeScanSessions
                        (Id, GameId, GameInstallPath, ActiveModIdsJson, CleanModIdsJson, BlockedModIdsJson, State, UpdatedAt)
                    VALUES ($id, $game, $path, $mods, $mods, '[]', 'SCAN_COMPLETE', $time);
                    """;
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                command.Parameters.AddWithValue("$path", root);
                command.Parameters.AddWithValue("$mods", JsonSerializer.Serialize(new[] { mod.Id.ToString("D") }));
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }
            await safeScan.RecoverInterruptedSessionsAsync();
            var recovered = Assert.Single(await repository.GetByGameAsync(game.Id));
            Assert.Equal("BŁĄD", recovered.Status);
            Assert.Contains("pozostaje wycofane", recovered.ErrorMessage);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task SafeScanRecovery_ReportsRestoreFailureWithoutDiscardingUncertainState(bool? rollbackCompleted)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "fixture.zip");
            await File.WriteAllTextAsync(archive, "benign fixture");
            var mod = new Mod { GameId = game.Id, Name = "Fixture", ArchivePath = archive, Status = "WYŁĄCZONY" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var results = new ModShieldResults(paths);
            var safeScan = new SafeScanService(paths, repository,
                new ConfigurationTestModLibraryService(mod.Id, rollbackCompleted),
                new FakeRelayShield(actualHashes: true), results,
                gameOperations: new GameOperationState());
            await safeScan.ScanAsync(game, []);
            await results.RecordAsync(mod, ScanResult(archive, "CLEAN"), null);
            await using (var connection = new SqliteConnection($"Data Source={paths.ShieldDatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO SafeScanSessions
                        (Id, GameId, GameInstallPath, ActiveModIdsJson, CleanModIdsJson, BlockedModIdsJson, State, UpdatedAt)
                    VALUES ($id, $game, $path, $mods, $mods, '[]', 'SCAN_COMPLETE', $time);
                    """;
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                command.Parameters.AddWithValue("$path", root);
                command.Parameters.AddWithValue("$mods", JsonSerializer.Serialize(new[] { mod.Id.ToString("D") }));
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => safeScan.RecoverInterruptedSessionsAsync());
            Assert.Contains("Symulowany błąd instalacji", error.Message);
            Assert.Equal(rollbackCompleted != true, await safeScan.HasPendingRecoveryAsync(game.Id));
            Assert.Equal("BŁĄD", Assert.Single(await repository.GetByGameAsync(game.Id)).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("RECOVERY_REQUIRED")]
    [InlineData("STARTED")]
    public async Task SafeScanRecovery_PreservesFailedWithdrawalForManualInvestigation(string sessionState)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = new Mod { GameId = game.Id, Name = "Fixture", Status = "AKTYWNY" };
            await repository.UpsertAsync(mod);
            var shield = new FakeRelayShield();
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var safeScan = new SafeScanService(
                paths, repository, library, shield, gameOperations: new GameOperationState());
            await safeScan.RecoverInterruptedSessionsAsync();
            await using (var connection = new SqliteConnection($"Data Source={paths.ShieldDatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO SafeScanSessions
                        (Id, GameId, GameInstallPath, ActiveModIdsJson, CleanModIdsJson, BlockedModIdsJson, State, UpdatedAt)
                    VALUES ($id, $game, $path, $mods, '[]', $mods, $state, $time);
                    """;
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                command.Parameters.AddWithValue("$path", root);
                command.Parameters.AddWithValue("$mods", JsonSerializer.Serialize(new[] { mod.Id.ToString("D") }));
                command.Parameters.AddWithValue("$state", sessionState);
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => safeScan.RecoverInterruptedSessionsAsync());
            Assert.Contains("nie może potwierdzić bezpiecznego wycofania", error.Message);
            Assert.True(await safeScan.HasPendingRecoveryAsync(game.Id));
            Assert.Equal("AKTYWNY", Assert.Single(await repository.GetByGameAsync(game.Id)).Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() => safeScan.ScanAsync(game, [mod]));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScan_BlocksWhenGameIsRunningBeforeWithdrawingMods()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Active fixture",
                Status = "AKTYWNY"
            };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var shield = new FakeRelayShield();
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var safeScan = new SafeScanService(
                paths,
                repository,
                library,
                shield,
                new ModShieldResults(paths),
                new FakeRunningGameDetector(isRunning: true),
                new GameOperationState());

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => safeScan.ScanAsync(game, [mod]));

            Assert.Contains("Zamknij uruchomioną grę", exception.Message);
            Assert.Equal(0, shield.ScanCalls);
            Assert.Equal("AKTYWNY", Assert.Single(await repository.GetByGameAsync(game.Id)).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScan_BlocksWhenGameOperationGateIsBusyBeforeAnyScanStateIsCreated()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var game = new Game { Name = "Fixture", InstallPath = root };
            var operations = new GameOperationState();
            using var busyOperation = operations.BeginOperation(game.Id);
            var shield = new FakeRelayShield();
            var safeScan = new SafeScanService(
                paths,
                new SqliteModRepository(paths),
                new ModLibraryService(paths),
                shield,
                gameOperations: operations);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => safeScan.ScanAsync(game, []));

            Assert.Contains("Inna operacja", exception.Message);
            Assert.Equal(0, shield.ScanCalls);
            Assert.False(File.Exists(paths.ShieldDatabasePath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScan_FailsClosedWhenGameOperationGateIsUnavailable()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var game = new Game { Name = "Fixture", InstallPath = root };
            var shield = new FakeRelayShield();
            var safeScan = new SafeScanService(
                paths,
                new SqliteModRepository(paths),
                new ModLibraryService(paths),
                shield);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => safeScan.ScanAsync(game, []));

            Assert.Contains("bramki operacji", exception.Message);
            Assert.Equal(0, shield.ScanCalls);
            Assert.False(File.Exists(paths.ShieldDatabasePath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScan_BlocksWhenGameStateCannotBeVerified()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mod = new Mod { GameId = game.Id, Name = "Active fixture", Status = "AKTYWNY" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var shield = new FakeRelayShield();
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var safeScan = new SafeScanService(
                paths,
                repository,
                library,
                shield,
                new ModShieldResults(paths),
                new FakeRunningGameDetector(new IOException("Process state unavailable")),
                new GameOperationState());

            await Assert.ThrowsAsync<IOException>(() => safeScan.ScanAsync(game, [mod]));

            Assert.Equal(0, shield.ScanCalls);
            Assert.Equal("AKTYWNY", Assert.Single(await repository.GetByGameAsync(game.Id)).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RunningGameDetector_RecognizesTheConfiguredRunningProcess()
    {
        var executable = Process.GetCurrentProcess().MainModule?.FileName;
        Assert.False(string.IsNullOrWhiteSpace(executable));
        var game = new Game
        {
            Name = "Current process fixture",
            InstallPath = Path.GetTempPath(),
            ExecutablePath = executable
        };

        Assert.True(await new RunningGameDetector().IsRunningAsync(game));
    }

    [Fact]
    public async Task SafeScan_CancellationLeavesRecoverableSessionAndDoesNotRestoreUnscannedMods()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "fixture.zip");
            await File.WriteAllTextAsync(archive, "ordinary mod data");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Active fixture",
                ArchivePath = archive,
                Status = "AKTYWNY"
            };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            using var cancellation = new CancellationTokenSource();
            var shield = new FakeRelayShield(
                actualHashes: true,
                afterScan: _ => cancellation.Cancel());
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var safeScan = new SafeScanService(
                paths, repository, library, shield, gameOperations: new GameOperationState());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => safeScan.ScanAsync(game, [mod], cancellation.Token));

            await using (var connection = new SqliteConnection(
                $"Data Source={paths.ShieldDatabasePath};Mode=ReadOnly"))
            {
                await connection.OpenAsync();
                await using var state = connection.CreateCommand();
                state.CommandText = "SELECT State FROM SafeScanSessions ORDER BY UpdatedAt DESC LIMIT 1;";
                Assert.Equal("DEPLOYMENTS_WITHDRAWN", await state.ExecuteScalarAsync());
            }

            await safeScan.RecoverInterruptedSessionsAsync();

            var recovered = Assert.Single(await repository.GetByGameAsync(game.Id));
            Assert.Equal("BŁĄD", recovered.Status);
            Assert.Contains("pozostaje wycofane", recovered.ErrorMessage);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScanRecovery_KeepsCorruptedSessionPendingForExplicitRepair()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            var shield = new FakeRelayShield();
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var safeScan = new SafeScanService(
                paths,
                new SqliteModRepository(paths),
                library,
                shield,
                gameOperations: new GameOperationState());
            await safeScan.RecoverInterruptedSessionsAsync();
            await using (var connection = new SqliteConnection(
                $"Data Source={paths.ShieldDatabasePath};Mode=ReadWriteCreate"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO SafeScanSessions
                        (Id, GameId, GameInstallPath, ActiveModIdsJson, CleanModIdsJson,
                         BlockedModIdsJson, State, UpdatedAt)
                    VALUES ($id, $game, $path, '[]', '{', '[]', 'STARTED', $time);
                    """;
                command.Parameters.AddWithValue("$id", sessionId.ToString("D"));
                command.Parameters.AddWithValue("$game", gameId.ToString("D"));
                command.Parameters.AddWithValue("$path", root);
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAsync<InvalidDataException>(
                () => safeScan.RecoverInterruptedSessionsAsync());

            await using var verify = new SqliteConnection(
                $"Data Source={paths.ShieldDatabasePath};Mode=ReadOnly");
            await verify.OpenAsync();
            await using var stateQuery = verify.CreateCommand();
            stateQuery.CommandText = "SELECT State FROM SafeScanSessions WHERE Id = $id;";
            stateQuery.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            Assert.Equal("STARTED", await stateQuery.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SafeScanRecovery_DoesNotMutateSessionWithoutExclusiveOperationGate(bool gateUnavailable)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            var operations = new GameOperationState();
            using var busyOperation = gateUnavailable ? null : operations.BeginOperation(gameId);
            var safeScan = new SafeScanService(
                paths,
                new SqliteModRepository(paths),
                new ModLibraryService(paths),
                new FakeRelayShield(),
                gameOperations: gateUnavailable ? null : operations);
            await safeScan.RecoverInterruptedSessionsAsync();
            await using (var connection = new SqliteConnection(
                $"Data Source={paths.ShieldDatabasePath};Mode=ReadWriteCreate"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO SafeScanSessions
                        (Id, GameId, GameInstallPath, ActiveModIdsJson, CleanModIdsJson,
                         BlockedModIdsJson, State, UpdatedAt)
                    VALUES ($id, $game, $path, '[]', '[]', '[]', 'SCAN_COMPLETE', $time);
                    """;
                command.Parameters.AddWithValue("$id", sessionId.ToString("D"));
                command.Parameters.AddWithValue("$game", gameId.ToString("D"));
                command.Parameters.AddWithValue("$path", root);
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => safeScan.RecoverInterruptedSessionsAsync());

            Assert.Contains(
                gateUnavailable ? "bramka operacji jest niedostępna" : "inna operacja jest w toku",
                error.Message,
                StringComparison.OrdinalIgnoreCase);
            Assert.True(await safeScan.HasPendingRecoveryAsync(gameId));
            await using var verify = new SqliteConnection(
                $"Data Source={paths.ShieldDatabasePath};Mode=ReadOnly");
            await verify.OpenAsync();
            await using var stateQuery = verify.CreateCommand();
            stateQuery.CommandText = "SELECT State FROM SafeScanSessions WHERE Id = $id;";
            stateQuery.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            Assert.Equal("SCAN_COMPLETE", await stateQuery.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModImport_ConnectsArchiveAndExtractedScansToStoredMod()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var archive = Path.Combine(root, "import.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                await using var stream = zip.CreateEntry("content.pak").Open();
                await stream.WriteAsync("fixture"u8.ToArray());
            }
            var game = new Game { Name = "Fixture", InstallPath = root };
            var shield = new FakeRelayShield(actualHashes: true);
            var service = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var imported = await service.ImportAsync(game.Id, game.Name, root, archive);
            var mod = new Mod
            {
                Id = imported.ModId, GameId = game.Id, Name = imported.Name, ArchivePath = imported.ArchivePath
            };
            Assert.NotNull(imported.ArchiveScan);
            Assert.NotNull(imported.ExtractedScan);
            Assert.Equal(game.Id, imported.ArchiveScan.GameId);
            Assert.Equal(imported.ModId, imported.ArchiveScan.ModId);
            Assert.Equal(game.Id, imported.ExtractedScan.GameId);
            Assert.Equal(imported.ModId, imported.ExtractedScan.ModId);
            var results = new ModShieldResults(paths);
            await results.RecordAsync(mod, imported.ArchiveScan, imported.ExtractedScan);
            Assert.Equal(100, (await results.GetSummaryAsync(game.Id, [mod])).Percent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentDuplicateImportsReuseThePersistedModIdentity()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var firstArchive = Path.Combine(root, "first.zip");
            using (var zip = ZipFile.Open(firstArchive, ZipArchiveMode.Create))
            {
                await using var stream = zip.CreateEntry("content.pak").Open();
                await stream.WriteAsync("same archive bytes"u8.ToArray());
            }
            var secondArchive = Path.Combine(root, "second.zip");
            File.Copy(firstArchive, secondArchive);

            var game = new Game { Name = "Fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var shield = new FakeRelayShield(actualHashes: true);
            var service = new ModLibraryService(
                paths,
                new ModWarehouseService(paths),
                shield,
                modRepository: repository);

            var results = await Task.WhenAll(
                service.ImportAsync(game.Id, game.Name, root, firstArchive),
                service.ImportAsync(game.Id, game.Name, root, secondArchive));

            Assert.Single(results, result => !result.IsAlreadyInLibrary);
            Assert.Single(results, result => result.IsAlreadyInLibrary);
            Assert.Single(results.Select(result => result.ModId).Distinct());
            var stored = Assert.Single(await repository.GetByGameAsync(game.Id));
            await repository.UpsertAsync(stored with { Status = "WYŁĄCZONY" });

            var repeated = await service.ImportAsync(
                game.Id, game.Name, root, secondArchive);

            Assert.True(repeated.IsAlreadyInLibrary);
            Assert.Equal(stored.Id, repeated.ModId);
            Assert.Equal("WYŁĄCZONY", repeated.ExistingMod?.Status);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await repository.GetByGameAsync(game.Id)).Status);
            Assert.Equal(2, shield.ScanCalls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UpdatePreparationPinsArchiveAndVerifiesScannedBytes()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var archive = Path.Combine(root, "update.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                await using var stream = zip.CreateEntry("content.pak").Open();
                await stream.WriteAsync("safe fixture"u8.ToArray());
            }
            var attempted = false;
            var shield = new FakeRelayShield(actualHashes: true, afterScan: path =>
            {
                if (!path.Equals(archive, StringComparison.OrdinalIgnoreCase))
                    return;
                attempted = true;
                Assert.Throws<IOException>(() => File.WriteAllText(path, "changed"));
            });
            var game = new Game { Name = "Fixture", InstallPath = root };
            var mod = new Mod { GameId = game.Id, Name = "Fixture" };
            var service = new ModLibraryService(paths, new ModWarehouseService(paths), shield);

            var prepared = await service.PrepareUpdateArchiveAsync(game, mod, archive);

            Assert.True(attempted);
            Assert.Equal(
                prepared.ArchiveScan!.Sha256,
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(prepared.ArchivePath))),
                ignoreCase: true);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UpdatePreparationRejectsArchiveHashDifferentFromShieldScan()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var archive = Path.Combine(root, "update.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                await using var stream = zip.CreateEntry("content.pak").Open();
                await stream.WriteAsync("safe fixture"u8.ToArray());
            }
            var game = new Game { Name = "Fixture", InstallPath = root };
            var mod = new Mod { GameId = game.Id, Name = "Fixture" };
            var service = new ModLibraryService(
                paths,
                new ModWarehouseService(paths),
                new FakeRelayShield(actualHashes: false));

            var error = await Assert.ThrowsAsync<IOException>(
                () => service.PrepareUpdateArchiveAsync(game, mod, archive));

            Assert.Contains("SHIELD", error.Message);
            Assert.Empty(Directory.EnumerateFiles(paths.ModsDirectory, "*", SearchOption.AllDirectories));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafeScanThreatLeavesActiveModUndeployed()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = paths.DatabasePath,
                    Mode = SqliteOpenMode.ReadWrite
                }.ToString()))
            {
                await connection.OpenAsync();
            }

            var archivePath = Path.Combine(root, "threat.zip");
            await File.WriteAllTextAsync(archivePath, "fake threat fixture");

            var gameId = Guid.NewGuid();
            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = gameId,
                Name = "Threat Fixture",
                ArchivePath = archivePath,
                ArchiveSize = new FileInfo(archivePath).Length,
                Status = "AKTYWNY"
            };
            var game = new Game
            {
                Id = gameId,
                Name = "Safe Scan Fixture",
                InstallPath = root
            };
            var repository = new SqliteModRepository(paths);
            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = paths.DatabasePath,
                    Mode = SqliteOpenMode.ReadWrite
                }.ToString()))
            {
                await connection.OpenAsync();
                await using var insertGame = connection.CreateCommand();
                insertGame.CommandText = """
                    INSERT INTO Games
                        (Id, Name, InstallPath, Platform, Version, AddedAt)
                    VALUES
                        ($id, $name, $installPath, 'Inna / ręczna', NULL,
                         '2026-11-29T14:00:00.0000000+00:00');
                    """;
                insertGame.Parameters.AddWithValue("$id", game.Id.ToString("D"));
                insertGame.Parameters.AddWithValue("$name", game.Name);
                insertGame.Parameters.AddWithValue("$installPath", game.InstallPath);
                await insertGame.ExecuteNonQueryAsync();
            }
            await repository.UpsertAsync(mod);

            var shield = new FakeRelayShield("THREAT_FOUND", detectedThreat: "EICAR-Test-File");
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield);
            var safeScan = new SafeScanService(
                paths, repository, library, shield, gameOperations: new GameOperationState());
            var result = await safeScan.ScanAsync(game, [mod]);

            Assert.Equal(1, result.ActiveBeforeScan);
            Assert.Equal(1, result.Scanned);
            Assert.Equal(1, result.Threats);
            Assert.Empty(result.RestoredModIds);
            Assert.Equal("BŁĄD", Assert.Single(result.UpdatedMods).Status);

            await using var shieldConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = paths.ShieldDatabasePath,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString());
            await shieldConnection.OpenAsync();
            await using var sessionCommand = shieldConnection.CreateCommand();
            sessionCommand.CommandText =
                "SELECT COUNT(*) FROM SafeScanSessions WHERE State = 'COMPLETED';";
            Assert.Equal(1, Convert.ToInt32(await sessionCommand.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_UsesPersistentShieldDatabaseAndMigratesLegacyHistory()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();

            Assert.True(Directory.Exists(paths.ShieldDirectory));
            Assert.Equal(
                Path.Combine(paths.RootDirectory, "Shield", "shield.db"),
                paths.ShieldDatabasePath);
            Assert.True(File.Exists(paths.ShieldDatabasePath));

            await using (var relayConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = paths.DatabasePath,
                    Mode = SqliteOpenMode.ReadWrite
                }.ToString()))
            {
                await relayConnection.OpenAsync();
                await using var insert = relayConnection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO RelayShieldScans
                        (Id, TargetPath, TargetName, Status, ExitCode, Output, Sha256, Size,
                         AntivirusSignatureVersion, DetectedThreatsJson, WasQuarantined, ThreatCount, ScannedAt)
                    VALUES
                        ('11111111-1111-1111-1111-111111111111', 'C:\\test.zip', 'test.zip',
                         'CLEAN', 0, 'no threats', 'abc', 123, NULL, '[]', 0, 0,
                         '2026-11-29T14:00:00.0000000+00:00');
                    """;
                await insert.ExecuteNonQueryAsync();
            }

            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var history = await new RelayShieldService(paths).GetHistoryAsync();

            Assert.Contains(history, scan =>
                scan.Id == Guid.Parse("11111111-1111-1111-1111-111111111111"));

            await using var shieldConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = paths.ShieldDatabasePath,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString());
            await shieldConnection.OpenAsync();
            await using var count = shieldConnection.CreateCommand();
            count.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'RelayShieldScans';";
            Assert.Equal(1, Convert.ToInt32(await count.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_DetectsKnownEicarArchive()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var target = Path.Combine(root, "RELAY_SHIELD_EICAR_TEST.zip");
            using (var archive = ZipFile.Open(target, ZipArchiveMode.Create))
            {
                await using var entry = archive.CreateEntry("eicar.com").Open();
                await entry.WriteAsync(
                    "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*"u8.ToArray());
            }

            var helper = typeof(RelayShieldService).GetMethod(
                "DetectKnownEicarSignatureAsync",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(helper);

            var detectedTask = Assert.IsAssignableFrom<Task<bool>>(
                helper.Invoke(null, [target, CancellationToken.None])!);
            Assert.True(await detectedTask || !File.Exists(target));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_FullScanDetectsKnownEicarArchive()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var target = Path.Combine(root, "RELAY_SHIELD_Test_04.zip");
            using (var archive = ZipFile.Open(target, ZipArchiveMode.Create))
            {
                await using var entry = archive.CreateEntry("eicar.com").Open();
                await entry.WriteAsync(
                    "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*"u8.ToArray());
            }

            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var result = await new RelayShieldService(paths).ScanAsync(target);

            Assert.Equal("THREAT_FOUND", result.Status);
            Assert.Contains(result.DetectedThreats,
                name => name.Contains("EICAR", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Scan finished.\r\nScanning C:\\test.zip found 1 threats.\r\nCleaning finished.", "THREAT_FOUND", 1)]
    [InlineData("Scan finished.\r\nScanning C:\\test.zip found no threats.", "CLEAN", 0)]
    [InlineData("Scan finished.\r\nNo detections found.", "CLEAN", 0)]
    [InlineData("No threat detected; no detections found.", "CLEAN", 0)]
    [InlineData("Threat detection history contains no entries.", "INCONCLUSIVE", 0)]
    [InlineData("ActionTaken: Quarantine", "QUARANTINE", 0)]
    [InlineData("Scan interrupted.\r\nMicrosoft Defender scan exceeded the 45 second timeout.", "INTERRUPTED", 0)]
    public void RelayShield_ParseStatusAndThreatCountFromRealOutput(
        string output,
        string expectedStatus,
        int expectedThreatCount)
    {
        var type = typeof(RelayShieldService);
        var parseStatus = type.GetMethod(
            "ParseScanStatus",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var parseCount = type.GetMethod(
            "ParseThreatCount",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        Assert.NotNull(parseStatus);
        Assert.NotNull(parseCount);
        Assert.Equal(
            expectedStatus,
            (string)parseStatus.Invoke(null, [0, output])!);
        Assert.Equal(
            expectedThreatCount,
            (int)parseCount.Invoke(null, [output, 0])!);
    }

    [Fact]
    public void RelayShield_ThreatHistoryRequiresAnExactTargetPath()
    {
        var helper = typeof(RelayShieldService).GetMethod(
            "ResourceMatchesTarget",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(helper);

        var target = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fixture.zip"));
        Assert.True((bool)helper.Invoke(null, [$"file:{target}->eicar.txt", target])!);
        Assert.False((bool)helper.Invoke(null, [$"file:{Path.Combine(Path.GetTempPath(), "other", "fixture.zip")}", target])!);
        Assert.False((bool)helper.Invoke(null, [$"file:{target}.backup", target])!);
    }

    [Fact]
    public void RelayShield_ParsesPowerShellDatesAndQuarantineStatus()
    {
        var type = typeof(RelayShieldService);
        var parseDate = type.GetMethod(
            "ParseDetectionTime",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var isQuarantined = type.GetMethod(
            "IsQuarantinedDetection",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(parseDate);
        Assert.NotNull(isQuarantined);

        var expected = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var parsed = (DateTimeOffset?)parseDate.Invoke(null, [$"/Date({expected})/"]);
        Assert.Equal(expected, parsed?.ToUnixTimeMilliseconds());

        using var quarantined = JsonDocument.Parse("""{"ThreatStatusID":3}""");
        using var removed = JsonDocument.Parse("""{"ThreatStatusID":4}""");
        Assert.True((bool)isQuarantined.Invoke(null, [quarantined.RootElement])!);
        Assert.False((bool)isQuarantined.Invoke(null, [removed.RootElement])!);
    }

    [Fact]
    public async Task SteamHero_DownloadsOnceAndUsesItsOwnCache()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var handler = new ArtworkHandler();
            using var client = new HttpClient(handler);
            var service = new SteamGameArtworkService(paths, new FileOperationLogger(paths), client);

            Assert.Null(await service.GetSteamHeroAsync("../invalid"));
            var first = await service.GetSteamHeroAsync("1962700");
            Assert.Equal(first, await service.GetSteamHeroAsync("1962700"));
            Assert.True(File.Exists(first));
            Assert.Equal("/steam/apps/1962700/library_hero.jpg", Assert.Single(handler.Paths));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SteamHero_FallsBackToOfficialScreenshotAndCachesIt(bool heroMissing)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var handler = new ArtworkHandler { HeroMissing = heroMissing, InvalidHero = !heroMissing };
            using var client = new HttpClient(handler);
            var service = new SteamGameArtworkService(paths, new FileOperationLogger(paths), client);

            var path = await service.GetSteamHeroAsync("1962700");
            Assert.True(File.Exists(path));
            Assert.Equal(path, await service.GetSteamHeroAsync("1962700"));
            Assert.Equal(3, handler.Paths.Count);
            Assert.Equal("/screenshots/example.jpg", handler.Paths[2]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SteamHero_RejectsUntrustedScreenshotAndHonorsCancellation()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var handler = new ArtworkHandler { HeroMissing = true, ScreenshotUrl = "https://example.com/image.jpg" };
            using var client = new HttpClient(handler);
            var service = new SteamGameArtworkService(paths, new FileOperationLogger(paths), client);
            Assert.Null(await service.GetSteamHeroAsync("1962700"));
            Assert.Equal(2, handler.Paths.Count);
            Assert.False(File.Exists(Path.Combine(paths.RootDirectory, "GameArtwork", "1962700.image")));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetSteamHeroAsync("1962700", cancelled.Token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SteamBanner_DownloadsOnceAndUsesLocalCache()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var handler = new BannerHandler();
            using var client = new HttpClient(handler);
            var service = new GameIconService(paths, new FileOperationLogger(paths), client);

            Assert.Null(await service.GetSteamBannerAsync("../invalid"));
            var first = await service.GetSteamBannerAsync("2073850");
            var second = await service.GetSteamBannerAsync("2073850");

            Assert.NotNull(first);
            Assert.Equal(first, second);
            Assert.True(File.Exists(first));
            Assert.Equal(1, handler.RequestCount);
            Assert.Equal("/steam/apps/2073850/library_hero.jpg", handler.RequestPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SteamBanner_RejectsInvalidImageWithoutCachingIt()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var handler = new BannerHandler { InvalidImage = true };
            using var client = new HttpClient(handler);
            var service = new GameIconService(paths, new FileOperationLogger(paths), client);

            Assert.Null(await service.GetSteamBannerAsync("2073850"));
            Assert.False(File.Exists(Path.Combine(paths.GameIconsDirectory, "Banners", "2073850_wide.jpg")));
            Assert.True(File.Exists(paths.LogPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SettingsStore_RoundTripsSettings()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            IAppSettingsStore store = new JsonAppSettingsStore(paths);
            var expected = new AppSettings
            {
                Theme = "Orange / Black",
                Language = "en-US",
                DynamicPushEnabled = false,
                DynamicHaloEnabled = false,
                SoftShadowEnabled = false,
                AnimationsEnabled = false
            };

            await store.SaveAsync(expected);
            var actual = await store.LoadAsync();

            Assert.Equal(expected, actual);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SettingsStore_RejectsUnsupportedPersistedValues()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            await File.WriteAllTextAsync(paths.SettingsPath,
                """{"Theme":"Orange / Black","Language":"xx-XX"}""");
            IAppSettingsStore store = new JsonAppSettingsStore(paths);

            var error = await Assert.ThrowsAsync<InvalidDataException>(
                () => store.LoadAsync());

            Assert.Contains("language", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DatabaseInitializer_CreatesFoundationTables()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();

            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('Games', 'Mods', 'Settings');";

                Assert.Equal(3L, (long)(await command.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DatabaseInitializer_RerunsPartialMigrationIdempotentlyAndPreservesRows()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    PRAGMA user_version = 0;
                    CREATE TABLE Games (
                        Id TEXT NOT NULL PRIMARY KEY,
                        Name TEXT NOT NULL,
                        InstallPath TEXT NOT NULL,
                        ProfileId TEXT NULL,
                        AddedAt TEXT NOT NULL
                    );
                    INSERT INTO Games (Id, Name, InstallPath, ProfileId, AddedAt)
                    VALUES ('00000000-0000-0000-0000-000000000021', 'Partial migration game', 'C:\Games\Partial', NULL, '2025-01-01T00:00:00.0000000+00:00');
                    CREATE TABLE Bags (
                        Id TEXT NOT NULL PRIMARY KEY,
                        GameId TEXT NOT NULL,
                        Name TEXT NOT NULL,
                        IsActive INTEGER NOT NULL DEFAULT 0,
                        CreatedAt TEXT NOT NULL,
                        ModifiedAt TEXT NOT NULL
                    );
                    INSERT INTO Bags (Id, GameId, Name, IsActive, CreatedAt, ModifiedAt)
                    VALUES ('00000000-0000-0000-0000-000000000022', '00000000-0000-0000-0000-000000000021', 'Partial BAG', 1, '2025-01-01T00:00:00.0000000+00:00', '2025-01-01T00:00:00.0000000+00:00');
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = await new SqliteGameRepository(paths).GetAllAsync();
            var game = Assert.Single(games);
            Assert.Equal("Partial migration game", game.Name);
            Assert.Equal("C:\\Games\\Partial", game.InstallPath);

            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA user_version;";
                Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync()));
            }

            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gamesAfterSecondStart = await new SqliteGameRepository(paths).GetAllAsync();
            Assert.Single(gamesAfterSecondStart);
            Assert.Equal(game.Id, Assert.Single(gamesAfterSecondStart).Id);

            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var bagCommand = connection.CreateCommand();
                bagCommand.CommandText = "SELECT COUNT(*) FROM Bags;";
                Assert.Equal(1, Convert.ToInt32(await bagCommand.ExecuteScalarAsync()));
                await using var versionCommand = connection.CreateCommand();
                versionCommand.CommandText = "PRAGMA user_version;";
                Assert.Equal(1, Convert.ToInt32(await versionCommand.ExecuteScalarAsync()));
            }

            var databaseBackups = Directory.Exists(Path.Combine(paths.BackupsDirectory, "Database"))
                ? Directory.GetFiles(Path.Combine(paths.BackupsDirectory, "Database"), "relay-pre-migration-*.db")
                : [];
            Assert.NotEmpty(databaseBackups);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DatabaseInitializer_MigratesLegacyGamesWithoutDeletingRows()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE Games (
                        Id TEXT NOT NULL PRIMARY KEY,
                        Name TEXT NOT NULL,
                        InstallPath TEXT NOT NULL,
                        ProfileId TEXT NULL,
                        AddedAt TEXT NOT NULL
                    );
                    INSERT INTO Games (Id, Name, InstallPath, ProfileId, AddedAt)
                    VALUES ('00000000-0000-0000-0000-000000000001', 'Legacy Game', 'C:\Games\Legacy', NULL, '2025-01-01T00:00:00.0000000+00:00');
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = await new SqliteGameRepository(paths).GetAllAsync();

            var game = Assert.Single(games);
            Assert.Equal("Legacy Game", game.Name);
            Assert.Equal("C:\\Games\\Legacy", game.InstallPath);
            Assert.Equal("Nieznana", game.Platform);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameRepository_PersistsGameRejectsDuplicateAndOnlyDeletesDatabaseEntry()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var installPath = Path.Combine(root, "Installed Game");
            Directory.CreateDirectory(installPath);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var repository = new SqliteGameRepository(paths);
            var game = new Game
            {
                Name = "Installed Game",
                InstallPath = installPath,
                Platform = "Inna / ręczna"
            };

            await repository.UpsertAsync(game);
            var duplicate = game with { Id = Guid.NewGuid(), Name = "Duplicate" };
            await Assert.ThrowsAsync<InvalidOperationException>(() => repository.UpsertAsync(duplicate));

            var stored = Assert.Single(await repository.GetAllAsync());
            Assert.Equal(game.Id, stored.Id);
            Assert.True(await repository.DeleteAsync(game.Id));
            Assert.Empty(await repository.GetAllAsync());
            Assert.True(Directory.Exists(installPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameDetection_UsesSteamManifestAndRejectsMissingPaths()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var steamAppsPath = Path.Combine(root, "steamapps");
            var gamePath = Path.Combine(steamAppsPath, "common", "Fixture Game");
            Directory.CreateDirectory(gamePath);
            await File.WriteAllTextAsync(Path.Combine(steamAppsPath, "appmanifest_12345.acf"), """
                "AppState"
                {
                    "appid" "12345"
                    "name" "Fixture Game"
                    "installdir" "Fixture Game"
                }
                """);
            var steamArtworkPath = Path.Combine(steamAppsPath, "librarycache", "12345_library_600x900.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(steamArtworkPath)!);
            await File.WriteAllBytesAsync(steamArtworkPath, [1, 2, 3]);

            var result = await new GameDetectionService().DetectAsync(gamePath);

            Assert.Equal("Fixture Game", result.SuggestedName);
            Assert.Equal("Steam", result.Platform);
            Assert.Equal("12345", result.SourceAppId);
            Assert.True(result.IsRecognized);
            Assert.Equal(steamArtworkPath, result.LocalIconPath);
            await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
                new GameDetectionService().DetectAsync(Path.Combine(root, "missing")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameDetection_FindsCatalogGameInAdditionalSteamLibrary()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var steamRoot = Path.Combine(root, "Steam");
            var libraryRoot = Path.Combine(root, "SteamLibrary");
            var gamePath = Path.Combine(libraryRoot, "steamapps", "common", "Fixture Game");
            Directory.CreateDirectory(gamePath);
            Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps"));
            var escapedLibraryPath = libraryRoot.Replace("\\", "\\\\", StringComparison.Ordinal);
            await File.WriteAllTextAsync(
                Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
                "\"libraryfolders\"\r\n{\r\n  \"1\"\r\n  {\r\n    \"path\" \"" +
                escapedLibraryPath + "\"\r\n  }\r\n}");
            await File.WriteAllTextAsync(
                Path.Combine(libraryRoot, "steamapps", "appmanifest_2073850.acf"),
                """
                "AppState"
                {
                    "appid" "2073850"
                    "name" "THE FINALS"
                    "installdir" "Fixture Game"
                }
                """);

            var result = await new GameDetectionService([steamRoot])
                .FindInstalledSteamGameAsync("2073850");

            Assert.NotNull(result);
            Assert.Equal(Path.GetFullPath(gamePath), result.InstallPath);
            Assert.Equal("THE FINALS", result.SuggestedName);
            Assert.Equal("2073850", result.SourceAppId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameDetection_PrefersGameExecutableOverInstallerTools()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gamePath = Path.Combine(root, "Fixture Game");
            Directory.CreateDirectory(gamePath);
            await File.WriteAllTextAsync(Path.Combine(gamePath, "Setup.exe"), "not an executable");
            var gameExecutable = Path.Combine(gamePath, "Fixture Game.exe");
            await File.WriteAllTextAsync(gameExecutable, "test fixture");

            var result = await new GameDetectionService().DetectAsync(gamePath);

            Assert.Equal(gameExecutable, result.ExecutablePath);
            Assert.False(result.IsRecognized);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SteamCatalog_SearchesAndCachesCaseInsensitiveQueries()
    {
        var handler = new CatalogHandler();
        using var client = new HttpClient(handler);
        var catalog = new SteamGameCatalog(client);

        var first = await catalog.SearchAsync("the final");
        var second = await catalog.SearchAsync("THE FINAL");
        var year = await catalog.GetReleaseYearAsync("2073850");
        var cachedYear = await catalog.GetReleaseYearAsync("2073850");

        Assert.Equal("THE FINALS", Assert.Single(first).Name);
        Assert.Equal("2073850", Assert.Single(second).Id);
        Assert.Equal("https://cdn.example.com/finals.jpg", first.Single().TinyImageUrl);
        Assert.Equal(2023, year);
        Assert.Equal(year, cachedYear);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task EngineDetection_BuildVersionAtNestedDepthAwardsUnrealPoints()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var buildDirectory = Path.Combine(root, "deep", "game", "Engine", "Build");
            Directory.CreateDirectory(buildDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(buildDirectory, "Build.version"),
                """
                {
                  "MajorVersion": 5,
                  "MinorVersion": 4,
                  "PatchVersion": 1,
                  "Changelist": 123456,
                  "BuildId": "UE5-Test"
                }
                """);
            var binaries = Path.Combine(root, "deep", "game", "Binaries", "Win64");
            var paks = Path.Combine(root, "deep", "game", "Content", "Paks");
            Directory.CreateDirectory(binaries);
            Directory.CreateDirectory(paks);
            await File.WriteAllBytesAsync(
                Path.Combine(binaries, "Fixture-Win64-Shipping.exe"),
                Encoding.UTF8.GetBytes("fixture ++UE5+Release-5.4.0 fixture"));
            await using (var pak = File.Create(Path.Combine(paks, "Fixture.pak")))
            {
                await pak.WriteAsync(new byte[64]);
                pak.Seek(-4, SeekOrigin.End);
                await pak.WriteAsync(new byte[] { 0xE1, 0x12, 0x6F, 0x5A });
            }

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.True(result.Score >= 60);
            Assert.Equal("UE", result.Status);
            Assert.Equal("Unreal Engine 5", result.EngineName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_ExeScanAsciiReleaseMarkerReturnsUE()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var win64 = Path.Combine(root, "Game", "Binaries", "Win64");
            Directory.CreateDirectory(win64);
            var exe = Path.Combine(win64, "Game-Win64-Shipping.exe");
            await WriteValidPeExecutableAsync(
                exe,
                Encoding.ASCII.GetBytes("+++UE5+Release-5.4.1 /Script/Engine FEngineLoop"));

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("UE", result.Status);
            Assert.True(result.UnrealScore >= 70);
            Assert.Equal(exe, result.DetectedExecutablePath);
            Assert.Contains("Unreal Engine 5", result.EngineName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_ExeScanUtf16ReleaseMarkerReturnsUE()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var win64 = Path.Combine(root, "Game", "Binaries", "Win64");
            Directory.CreateDirectory(win64);
            var exe = Path.Combine(win64, "Game-Win64-Shipping.exe");
            await WriteValidPeExecutableAsync(
                exe,
                Encoding.Unicode.GetBytes("+++UE4+Release-4.27.2 UnrealEngine"));

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("UE", result.Status);
            Assert.Equal(exe, result.DetectedExecutablePath);
            Assert.Contains("Unreal Engine 4", result.EngineName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_HardlinkDeploymentStoresMethodAndRemovesOnlyDeployedFile()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var pakDirectory = Path.Combine(gameDirectory, "Content", "Paks", "~mods");
            Directory.CreateDirectory(pakDirectory);
            var archivePath = Path.Combine(root, "HardlinkMod.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("HardlinkMod/HardlinkMod.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync("UE_PAK"u8.ToArray());
            }

            var paths = new AppDataPaths(root);
            var gameBackups = new GameBackupService(paths);
            var service = new ModLibraryService(
                paths,
                relayShield: new FakeRelayShield(),
                gameBackups: gameBackups);
            var imported = await service.ImportAsync(
                Guid.NewGuid(), "FixtureGame", gameDirectory, archivePath);
            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType
            };

            var installed = await service.InstallAsync(mod, gameDirectory);

            Assert.Equal("AKTYWNY", installed.Status);
            Assert.NotEmpty(installed.DeploymentFiles);
            Assert.Contains(installed.DeploymentFiles, file =>
                file.Method is "HARDLINK" or "COPY");
            Assert.True(File.Exists(imported.ArchivePath));
            Assert.True(File.Exists(installed.CopiedFiles[0]));

            var disabled = await service.DisableAsync(mod with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = JsonSerializer.Serialize(installed.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(installed.BackupFiles)
            });
            Assert.Equal("WYŁĄCZONY", disabled.Status);
            Assert.False(File.Exists(installed.CopiedFiles[0]));
            Assert.True(File.Exists(imported.ArchivePath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VerifyDeploymentState_DetectsHardlinkReplacedByIndependentCopyWithoutRepairing()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Directory.CreateDirectory(Path.Combine(root, "Hardlink Game")).FullName;
            var gameId = Guid.NewGuid();
            var game = new Game { Id = gameId, Name = "Hardlink Game", InstallPath = gameDirectory };
            var archivePath = Path.Combine(root, "Hardlink Verification.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("HardlinkVerification/fixture.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync("HARDLINK_CONTENT"u8.ToArray());
            }

            var library = new ModLibraryService(
                paths,
                relayShield: new FakeRelayShield(),
                gameBackups: new GameBackupService(paths));
            var imported = await library.ImportAsync(gameId, game.Name, gameDirectory, archivePath);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = gameId,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = "AKTYWNY"
            };
            var deployed = await library.InstallAsync(mod, gameDirectory);
            var entryRecord = Assert.Single(deployed.DeploymentFiles);
            if (!entryRecord.Method.Equals("HARDLINK", StringComparison.OrdinalIgnoreCase))
                return;

            File.Delete(entryRecord.DestinationPath);
            File.Copy(entryRecord.SourcePath, entryRecord.DestinationPath);
            var before = await File.ReadAllBytesAsync(entryRecord.DestinationPath);
            var issues = await library.VerifyDeploymentStateAsync(game, [mod with
            {
                CopiedFilesJson = JsonSerializer.Serialize(deployed.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(deployed.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(deployed.DeploymentFiles)
            }]);

            Assert.Contains(issues.Issues, issue => issue.Code == "HardlinkInvalid");
            Assert.Equal(before, await File.ReadAllBytesAsync(entryRecord.DestinationPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_ReinstallsDeletedDeploymentFromPermanentStorage()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Directory.CreateDirectory(Path.Combine(root, "Recovery Game")).FullName;
            var games = new SqliteGameRepository(paths);
            var game = new Game { Name = "Recovery Game", InstallPath = gameDirectory };
            await games.UpsertAsync(game);
            var source = Path.Combine(root, "RecoverableMod.zip");
            using (var archive = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("RecoverableMod/RecoverableMod.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync("RECOVERABLE_MOD"u8.ToArray());
            }

            var library = new ModLibraryService(
                paths,
                relayShield: new FakeRelayShield(),
                gameBackups: new GameBackupService(paths));
            var imported = await library.ImportAsync(game.Id, game.Name, gameDirectory, source);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = game.Id,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = imported.Status
            };
            var installed = await library.InstallAsync(mod, gameDirectory);
            Assert.Equal("AKTYWNY", installed.Status);
            var destination = Assert.Single(installed.CopiedFiles);
            var originalHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(destination)))
                .ToLowerInvariant();
            File.Delete(destination);

            var reinstalled = await library.InstallAsync(mod with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = JsonSerializer.Serialize(installed.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(installed.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(installed.DeploymentFiles)
            }, gameDirectory);

            Assert.Equal("AKTYWNY", reinstalled.Status);
            Assert.Equal(originalHash, Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(destination))).ToLowerInvariant());
            Assert.Empty((await library.VerifyDeploymentStateAsync(game, [mod with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = JsonSerializer.Serialize(reinstalled.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(reinstalled.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(reinstalled.DeploymentFiles)
            }])).Issues);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_DisablingOneOfTwoOwnersPreservesTheirSharedDeployment()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Directory.CreateDirectory(Path.Combine(root, "Shared Game")).FullName;
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var game = new Game { Name = "Shared Game", InstallPath = gameDirectory };
            await games.UpsertAsync(game);
            var library = new ModLibraryService(
                paths,
                new ModWarehouseService(paths),
                new FakeRelayShield(),
                new GameBackupService(paths),
                gameRepository: games,
                modRepository: mods);

            async Task<Mod> ImportSharedModAsync(string name)
            {
                var source = Path.Combine(root, name + ".zip");
                using (var archive = ZipFile.Open(source, ZipArchiveMode.Create))
                {
                    var entry = archive.CreateEntry("Shared/Shared.pak");
                    await using var stream = entry.Open();
                    await stream.WriteAsync("SHARED_MOD_BYTES"u8.ToArray());
                }

                var imported = await library.ImportAsync(game.Id, game.Name, gameDirectory, source);
                var record = new Mod
                {
                    Id = imported.ModId,
                    GameId = game.Id,
                    Name = imported.Name,
                    ArchivePath = imported.ArchivePath,
                    ArchiveSize = imported.ArchiveSize,
                    Format = imported.Format,
                    ModType = imported.ModType,
                    Status = imported.Status
                };
                await mods.UpsertAsync(record);
                return record;
            }

            var first = await ImportSharedModAsync("First");
            var second = await ImportSharedModAsync("Second");
            var firstInstall = await library.InstallAsync(first, gameDirectory);
            first = first with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = JsonSerializer.Serialize(firstInstall.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(firstInstall.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(firstInstall.DeploymentFiles)
            };
            await mods.UpsertAsync(first);
            var secondInstall = await library.InstallAsync(second, gameDirectory);
            second = second with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = JsonSerializer.Serialize(secondInstall.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(secondInstall.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(secondInstall.DeploymentFiles)
            };
            await mods.UpsertAsync(second);
            Assert.Equal("AKTYWNY", firstInstall.Status);
            Assert.Equal("AKTYWNY", secondInstall.Status);

            var sharedDestination = Assert.Single(firstInstall.CopiedFiles);
            Assert.Equal(sharedDestination, Assert.Single(secondInstall.CopiedFiles));
            var sharedHash = Convert.ToHexString(SHA256.HashData(
                await File.ReadAllBytesAsync(sharedDestination))).ToLowerInvariant();
            var disabledFirst = await library.DisableAsync(first);

            Assert.Equal("WYŁĄCZONY", disabledFirst.Status);
            Assert.Equal(sharedHash, Convert.ToHexString(SHA256.HashData(
                await File.ReadAllBytesAsync(sharedDestination))).ToLowerInvariant());
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT Method FROM DeploymentRegistry WHERE ModId = $modId;";
                command.Parameters.AddWithValue("$modId", second.Id.ToString("D"));
                Assert.Equal("SHARED", await command.ExecuteScalarAsync());
            }

            var disabledSecond = await library.DisableAsync(second);
            Assert.Equal("WYŁĄCZONY", disabledSecond.Status);
            Assert.False(File.Exists(sharedDestination));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_InstallCommitsModRecordAndJournalBeforeReturning()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Directory.CreateDirectory(Path.Combine(root, "Atomic Install Game")).FullName;
            var game = new Game { Name = "Atomic Install Game", InstallPath = gameDirectory };
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            await games.UpsertAsync(game);
            var library = new ModLibraryService(
                paths,
                relayShield: new FakeRelayShield(),
                gameBackups: new GameBackupService(paths),
                gameRepository: games,
                modRepository: mods);

            var source = Path.Combine(root, "AtomicInstallMod.zip");
            using (var archive = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("AtomicInstallMod/AtomicInstallMod.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync("ATOMIC_INSTALL_BYTES"u8.ToArray());
            }

            var imported = await library.ImportAsync(game.Id, game.Name, gameDirectory, source);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = game.Id,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = "WYŁĄCZONY"
            };
            await mods.UpsertAsync(mod);

            var result = await library.InstallAsync(mod, gameDirectory);
            var persisted = Assert.Single(await mods.GetByGameAsync(game.Id));

            Assert.Equal("AKTYWNY", result.Status);
            Assert.Equal("AKTYWNY", persisted.Status);
            Assert.Equal(JsonSerializer.Serialize(result.DeploymentFiles), persisted.DeploymentFilesJson);
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT State FROM InstallTransactions WHERE ModId = $modId;";
                command.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
                Assert.Equal("COMPLETED", await command.ExecuteScalarAsync());
            }

            var restartedLibrary = new ModLibraryService(
                paths,
                gameRepository: games,
                modRepository: mods);
            Assert.Empty(await restartedLibrary.RecoverInterruptedInstallsAsync());
            Assert.Empty((await restartedLibrary.VerifyDeploymentStateAsync(game, [persisted])).Issues);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_DisablingUnchangedDeploymentPreservesOriginalGameFile()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var paks = Path.Combine(gameDirectory, "Content", "Paks", "~mods");
            Directory.CreateDirectory(paks);
            var destination = Path.Combine(paks, "Fixture.pak");
            await File.WriteAllTextAsync(destination, "UE_PAK");

            var archivePath = Path.Combine(root, "UnchangedMod.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("UnchangedMod/Fixture.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync("UE_PAK"u8.ToArray());
            }

            var backupService = new GameBackupService(paths);
            var library = new ModLibraryService(
                paths,
                new ModWarehouseService(paths),
                new FakeRelayShield(),
                backupService);
            var imported = await library.ImportAsync(
                gameId,
                "FixtureGame",
                gameDirectory,
                archivePath);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = gameId,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = imported.Status
            };
            var installed = await library.InstallAsync(mod, gameDirectory);
            Assert.Equal("UNCHANGED", Assert.Single(installed.DeploymentFiles).Method);

            var deployedMod = mod with
            {
                Status = installed.Status,
                CopiedFilesJson = JsonSerializer.Serialize(installed.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(installed.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(installed.DeploymentFiles)
            };
            var withdrawal = await library.WithdrawForSafeScanAsync(deployedMod);
            Assert.Equal("OSTRZEŻENIE", withdrawal.Status);
            Assert.Contains("Safe Scan", withdrawal.ErrorMessage);
            Assert.Equal("UE_PAK", await File.ReadAllTextAsync(destination));
            var disabled = await library.DisableAsync(deployedMod);

            Assert.Equal("WYŁĄCZONY", disabled.Status);
            Assert.Equal("UE_PAK", await File.ReadAllTextAsync(destination));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_DisablingSameNamedFilesRestoresTheirOwnGameBackups()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            var modId = Guid.NewGuid();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var modDirectory = Path.Combine(root, "warehouse", "Mod");
            var game = new Game { Id = gameId, Name = "FixtureGame", InstallPath = gameDirectory };
            var backupService = new GameBackupService(paths);
            var deployments = new List<ModDeploymentFile>();
            var backupFiles = new List<string>();
            var sources = new[] { "MOD_CONTENT_A", "MOD_CONTENT_B" };
            var originals = new[] { "ORIGINAL_A", "ORIGINAL_B" };

            for (var index = 0; index < 2; index++)
            {
                var folder = Path.Combine(gameDirectory, "mods-unpacked", "FixtureMod", $"part{index}");
                Directory.CreateDirectory(folder);
                var destination = Path.Combine(folder, "shared.dat");
                await File.WriteAllTextAsync(destination, originals[index]);
                await backupService.BackupOriginalFileAsync(game, destination);
                await File.WriteAllTextAsync(destination, sources[index]);

                var source = Path.Combine(modDirectory, $"part{index}", "shared.dat");
                Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                await File.WriteAllTextAsync(source, sources[index]);
                var perModBackup = Path.Combine(modDirectory, "backups", $"path{index}-shared.dat");
                Directory.CreateDirectory(Path.GetDirectoryName(perModBackup)!);
                await File.WriteAllTextAsync(perModBackup, originals[index]);
                backupFiles.Add(perModBackup);
                deployments.Add(new ModDeploymentFile
                {
                    GameId = gameId,
                    ModId = modId,
                    FileName = "shared.dat",
                    SourcePath = source,
                    DestinationPath = destination,
                    Method = "COPY",
                    Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sources[index])))
                        .ToLowerInvariant(),
                    Size = Encoding.UTF8.GetByteCount(sources[index])
                });
            }

            var mod = new Mod
            {
                Id = modId,
                GameId = gameId,
                Name = "Fixture Mod",
                ArchivePath = Path.Combine(modDirectory, "mod.zip"),
                Status = "AKTYWNY",
                BackupFilesJson = JsonSerializer.Serialize(backupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(deployments)
            };
            await File.WriteAllTextAsync(mod.ArchivePath, "archive");
            var library = new ModLibraryService(paths, gameBackups: backupService);

            var result = await library.DisableAsync(mod);

            Assert.Equal("WYŁĄCZONY", result.Status);
            Assert.Equal(originals[0], await File.ReadAllTextAsync(deployments[0].DestinationPath));
            Assert.Equal(originals[1], await File.ReadAllTextAsync(deployments[1].DestinationPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_DisableCanRetryWhenRegistryWriteFailsAfterRestore()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameId = Guid.NewGuid();
            var modId = Guid.NewGuid();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var destination = Path.Combine(gameDirectory, "Content", "fixture.dat");
            var source = Path.Combine(root, "warehouse", "fixture.dat");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            const string original = "ORIGINAL_GAME_CONTENT";
            const string deployed = "DEPLOYED_MOD_CONTENT";
            await File.WriteAllTextAsync(destination, original);
            await File.WriteAllTextAsync(source, deployed);

            var game = new Game { Id = gameId, Name = "FixtureGame", InstallPath = gameDirectory };
            var backups = new GameBackupService(paths);
            var backupPath = await backups.BackupOriginalFileAsync(game, destination);
            await File.WriteAllTextAsync(destination, deployed);

            var deployment = new ModDeploymentFile
            {
                GameId = gameId,
                ModId = modId,
                FileName = Path.GetFileName(destination),
                SourcePath = source,
                DestinationPath = destination,
                Method = "COPY",
                Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deployed)))
                    .ToLowerInvariant(),
                Size = Encoding.UTF8.GetByteCount(deployed)
            };
            var mod = new Mod
            {
                Id = modId,
                GameId = gameId,
                Name = "Fixture Mod",
                ArchivePath = Path.Combine(root, "fixture.zip"),
                Status = "AKTYWNY",
                DeploymentFilesJson = JsonSerializer.Serialize(new[] { deployment })
            };
            await File.WriteAllTextAsync(mod.ArchivePath, "synthetic archive");

            await using (var connection = new SqliteConnection(
                             $"Data Source={paths.DatabasePath};Mode=ReadWriteCreate"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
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
                    INSERT INTO DeploymentRegistry
                        (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
                    VALUES
                        ($gameId, $modId, $fileName, $sourcePath, $destinationPath, 'COPY', $sha256, $size, $deployedAt);
                    CREATE TRIGGER FailDeploymentRegistryDelete
                    BEFORE DELETE ON DeploymentRegistry
                    BEGIN
                        SELECT RAISE(FAIL, 'synthetic registry write failure');
                    END;
                    """;
                command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
                command.Parameters.AddWithValue("$modId", modId.ToString("D"));
                command.Parameters.AddWithValue("$fileName", deployment.FileName);
                command.Parameters.AddWithValue("$sourcePath", source);
                command.Parameters.AddWithValue("$destinationPath", destination);
                command.Parameters.AddWithValue("$sha256", deployment.Sha256);
                command.Parameters.AddWithValue("$size", deployment.Size);
                command.Parameters.AddWithValue("$deployedAt", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            var library = new ModLibraryService(paths, gameBackups: backups);

            await Assert.ThrowsAsync<SqliteException>(() => library.DisableAsync(mod));
            Assert.Equal(original, await File.ReadAllTextAsync(destination));
            Assert.True(File.Exists(backupPath));
            Assert.NotNull(await backups.GetVerifiedOriginalBackupAsync(gameId, destination));
            Assert.Equal(1, await CountDeploymentRowsAsync(paths.DatabasePath, modId));

            await using (var connection = new SqliteConnection(
                             $"Data Source={paths.DatabasePath};Mode=ReadWriteCreate"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "DROP TRIGGER FailDeploymentRegistryDelete;";
                await command.ExecuteNonQueryAsync();
            }

            var retry = await library.DisableAsync(mod);

            Assert.Equal("WYŁĄCZONY", retry.Status);
            Assert.Equal(original, await File.ReadAllTextAsync(destination));
            Assert.True(File.Exists(backupPath));
            Assert.Equal(0, await CountDeploymentRowsAsync(paths.DatabasePath, modId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DefaultAppDataPaths_UseRelayTestsTempRoot()
    {
        var paths = new AppDataPaths();

        Assert.Equal(TestEnvironment.RootDirectory, paths.RootDirectory);
        Assert.StartsWith(TestEnvironment.RootDirectory, paths.ModsDirectory);
        Assert.StartsWith(TestEnvironment.RootDirectory, paths.BackupsDirectory);
        Assert.False(paths.RootDirectory.StartsWith(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GameBackup_CopiesOnlyOverwrittenFileVerifiesSha256AndNeverOverwritesIt()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameDirectory = Path.Combine(root, "Subnautica 2");
            var pakDirectory = Path.Combine(gameDirectory, "Content", "Paks", "~mods");
            Directory.CreateDirectory(pakDirectory);
            var paths = new AppDataPaths(root);
            var gameId = Guid.NewGuid();
            var archivePath = Path.Combine(root, "FixtureMod.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("FixtureMod/fixture.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync("MOD_CONTENT"u8.ToArray());
            }

            var warehouse = new ModWarehouseService(paths);
            var service = new ModLibraryService(
                paths,
                warehouse,
                new FakeRelayShield(),
                new GameBackupService(paths));
            var imported = await service.ImportAsync(
                gameId,
                "Subnautica 2",
                gameDirectory,
                archivePath);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = gameId,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType
            };

            var firstInstall = await service.InstallAsync(mod, gameDirectory);
            Assert.Equal("AKTYWNY", firstInstall.Status);
            var destination = firstInstall.CopiedFiles.Single();
            await File.WriteAllTextAsync(destination, "ORIGINAL_GAME_CONTENT");

            var overwrite = await service.InstallAsync(mod, gameDirectory);
            Assert.Equal("AKTYWNY", overwrite.Status);
            Assert.Single(overwrite.BackupFiles);

            var backupGameFolder = Path.Combine(paths.BackupsDirectory, "Subnautica 2");
            var backupPath = Path.Combine(
                backupGameFolder,
                Path.GetRelativePath(gameDirectory, destination));
            Assert.Equal("ORIGINAL_GAME_CONTENT", await File.ReadAllTextAsync(backupPath));
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData("ORIGINAL_GAME_CONTENT"u8.ToArray())).ToLowerInvariant(),
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(backupPath))).ToLowerInvariant());
            Assert.Single(
                Directory.EnumerateFiles(backupGameFolder, "*", SearchOption.AllDirectories),
                path => !Path.GetFileName(path).StartsWith(
                    ".relay-backup-manifest.json",
                    StringComparison.Ordinal));

            await File.WriteAllTextAsync(destination, "UPDATED_GAME_CONTENT");
            var afterGameUpdate = await service.InstallAsync(mod, gameDirectory);
            Assert.Equal("AKTYWNY", afterGameUpdate.Status);
            Assert.Equal("ORIGINAL_GAME_CONTENT", await File.ReadAllTextAsync(backupPath));

            await File.WriteAllTextAsync(backupPath, "CORRUPTED_BACKUP");
            var disable = await service.DisableAsync(mod with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = JsonSerializer.Serialize(afterGameUpdate.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(afterGameUpdate.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(afterGameUpdate.DeploymentFiles),
                DeploymentMethod = afterGameUpdate.DeploymentMethod
            });
            Assert.Equal("OSTRZEŻENIE", disable.Status);
            Assert.Contains("zweryfikować kopii", disable.ErrorMessage);
            Assert.True(File.Exists(destination));

            await File.WriteAllTextAsync(destination, "USER_CHANGED_GAME_FILE");
            await Assert.ThrowsAnyAsync<IOException>(() => service.InstallAsync(mod, gameDirectory));
            Assert.Equal("USER_CHANGED_GAME_FILE", await File.ReadAllTextAsync(destination));

            File.Delete(backupPath);
            await Assert.ThrowsAnyAsync<IOException>(() => service.InstallAsync(mod, gameDirectory));
            Assert.Equal("USER_CHANGED_GAME_FILE", await File.ReadAllTextAsync(destination));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameBackup_RefusesToReuseOriginalsAfterInstallPathChanges()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameId = Guid.NewGuid();
            var firstInstall = Path.Combine(root, "first-install");
            var secondInstall = Path.Combine(root, "second-install");
            var firstOriginal = Path.Combine(firstInstall, "bin", "game.dll");
            var secondOriginal = Path.Combine(secondInstall, "bin", "game.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(firstOriginal)!);
            Directory.CreateDirectory(Path.GetDirectoryName(secondOriginal)!);
            await File.WriteAllTextAsync(firstOriginal, "first installation");
            await File.WriteAllTextAsync(secondOriginal, "second installation");

            var paths = new AppDataPaths(root);
            var backups = new GameBackupService(paths);
            var firstGame = new Game
            {
                Id = gameId,
                Name = "Fixture Game",
                InstallPath = firstInstall
            };
            var secondGame = firstGame with { InstallPath = secondInstall };
            var backupPath = await backups.BackupOriginalFileAsync(firstGame, firstOriginal);

            var issues = await backups.VerifyAsync(secondGame, []);
            Assert.Contains(issues, issue => issue.Code == "BackupInstallPathChanged");
            await Assert.ThrowsAsync<IOException>(() =>
                backups.BackupOriginalFileAsync(secondGame, secondOriginal));

            Assert.Equal("first installation", await File.ReadAllTextAsync(backupPath));
            Assert.Equal("second installation", await File.ReadAllTextAsync(secondOriginal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BackgroundVerification_DetectsCorruptBackupAndSkipsRunningOrBusyGames()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var gameDirectory = Path.Combine(root, "FixtureGame");
            Directory.CreateDirectory(gameDirectory);
            var game = new Game { Name = "Fixture Game", InstallPath = gameDirectory };
            await games.UpsertAsync(game);
            var originalPath = Path.Combine(gameDirectory, "bin", "game.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original game file");
            var backupService = new GameBackupService(paths);
            await backupService.BackupOriginalFileAsync(game, originalPath);
            var backupPath = Path.Combine(paths.BackupsDirectory, game.Name, "bin", "game.dll");
            Assert.Empty(await backupService.VerifyAsync(game, [originalPath]));
            var backupTimestamp = File.GetLastWriteTimeUtc(backupPath);
            var backupSize = new FileInfo(backupPath).Length;
            await File.WriteAllTextAsync(backupPath, "modified game file");
            File.SetLastWriteTimeUtc(backupPath, backupTimestamp);
            Assert.Equal(backupSize, new FileInfo(backupPath).Length);
            Assert.Equal(backupTimestamp, File.GetLastWriteTimeUtc(backupPath));
            var warehouse = new ModWarehouseService(paths);
            var archiveSourcePath = Path.Combine(root, "active-fixture.zip");
            await File.WriteAllTextAsync(archiveSourcePath, "mod content");
            var activeMod = new Mod
            {
                GameId = game.Id,
                Name = "Active fixture",
                Status = "AKTYWNY"
            };
            var storedArchivePath = await warehouse.StoreArchiveAsync(
                game,
                activeMod,
                archiveSourcePath);
            await File.WriteAllTextAsync(storedArchivePath, "bad content");
            await mods.UpsertAsync(activeMod with
            {
                ArchivePath = storedArchivePath,
                ArchiveSize = new FileInfo(storedArchivePath).Length
            });

            var operations = new GameOperationState();
            var library = new ModLibraryService(paths);
            var safeScans = new SafeScanService(
                paths,
                mods,
                library,
                new FakeRelayShield(),
                new ModShieldResults(paths),
                new FakeRunningGameDetector(isRunning: false),
                operations);
            var verifier = new BackgroundVerificationService(
                games,
                mods,
                library,
                backupService,
                safeScans,
                new FakeRunningGameDetector(isRunning: false),
                operations,
                new FileOperationLogger(paths),
                modWarehouse: warehouse);

            var issues = (await verifier.VerifyAsync()).Issues;
            Assert.Contains(issues, issue => issue.Code == "BackupHashMismatch");
            Assert.Contains(issues, issue => issue.Code == "ActiveModMissingFromRegistry");
            Assert.Contains(issues, issue => issue.Code == "ModIdentityAnalysisRequired");
            Assert.Contains(issues, issue => issue.Code == "ModArchiveFileChanged");
            Assert.Equal(
                "AKTYWNY",
                Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
            await using (var connection = new SqliteConnection(
                             $"Data Source={paths.DatabasePath};Mode=ReadWrite"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM ModConflictCheckResults;";
                Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync()));
            }

            File.Delete(backupPath);
            var missingBackupIssues = await backupService.VerifyAsync(game, [originalPath]);
            Assert.Contains(missingBackupIssues, issue => issue.Code == "RequiredBackupMissing");

            await using (var connection = new SqliteConnection(
                             $"Data Source={paths.ShieldDatabasePath};Mode=ReadWriteCreate"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE SafeScanSessions (Id TEXT, GameId TEXT, State TEXT);
                    INSERT INTO SafeScanSessions (Id, GameId, State)
                    VALUES ($id, $gameId, 'STARTED');
                    """;
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                await command.ExecuteNonQueryAsync();
            }
            Assert.Empty((await verifier.VerifyAsync()).Issues);

            var runningVerifier = new BackgroundVerificationService(
                games,
                mods,
                library,
                backupService,
                safeScans,
                new FakeRunningGameDetector(isRunning: true),
                operations,
                new FileOperationLogger(paths));
            Assert.Empty((await runningVerifier.VerifyAsync()).Issues);

            using (operations.BeginOperation(game.Id))
                Assert.Empty((await verifier.VerifyAsync()).Issues);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VerifyDeploymentState_DoesNotFlagRestoredFileFromDisabledMod()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(Path.Combine(root, "data"));
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            Directory.CreateDirectory(gameDirectory);
            var destination = Path.Combine(gameDirectory, "Content", "Paks", "Fixture.pak");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllTextAsync(destination, "restored original");
            var game = new Game { Name = "Fixture Game", InstallPath = gameDirectory };
            var disabledMod = new Mod
            {
                GameId = game.Id,
                Name = "Disabled fixture",
                Status = "WYŁĄCZONY",
                DeploymentFilesJson = JsonSerializer.Serialize(new[]
                {
                    new ModDeploymentFile
                    {
                        GameId = game.Id,
                        ModId = Guid.NewGuid(),
                        DestinationPath = destination,
                        Method = "COPY"
                    }
                })
            };
            var library = new ModLibraryService(paths);

            var result = await library.VerifyDeploymentStateAsync(game, [disabledMod]);

            Assert.DoesNotContain(result.Issues, issue => issue.Code == "DisabledModStillDeployed");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RecoverOrphanedDeployment_RestoresVerifiedBackupAndRemovesRegistryEntry()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fixture = await CreateOrphanedDeploymentFixtureAsync(root);
            var detected = await fixture.Service.VerifyDeploymentStateAsync(fixture.Game, []);
            var issue = Assert.Single(detected.Issues);
            Assert.Equal("OrphanDeploymentRegistryEntry", issue.Code);
            Assert.Equal(fixture.ModId, issue.ModId);

            var result = await fixture.Service.RecoverOrphanedDeploymentAsync(
                fixture.Game,
                fixture.ModId,
                fixture.Destination);

            Assert.True(result.Completed, result.Description);
            Assert.Equal("original game file", await File.ReadAllTextAsync(fixture.Destination));
            Assert.Empty((await fixture.Service.VerifyDeploymentStateAsync(fixture.Game, [])).Issues);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RecoverOrphanedDeployment_RemainsCleanAfterStartupRecovery()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fixture = await CreateOrphanedDeploymentFixtureAsync(root);
            var duplicateDestination = Path.Combine(
                Path.GetDirectoryName(fixture.Destination)!,
                ".",
                Path.GetFileName(fixture.Destination));
            var deployment = new ModDeploymentFile
            {
                GameId = fixture.Game.Id,
                ModId = fixture.ModId,
                FileName = Path.GetFileName(fixture.Destination),
                SourcePath = Path.Combine(root, "missing-mod-source"),
                DestinationPath = fixture.Destination,
                Method = "COPY",
                Sha256 = Convert.ToHexString(SHA256.HashData("deployed mod archive"u8))
                    .ToLowerInvariant(),
                Size = "deployed mod archive"u8.Length
            };
            var duplicate = deployment with { DestinationPath = duplicateDestination };
            var transactionId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow.ToString("O");
            await using (var connection = new SqliteConnection(
                             $"Data Source={fixture.Paths.DatabasePath};Mode=ReadWriteCreate"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO DeploymentRegistry
                        (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
                    VALUES
                        ($gameId, $modId, $fileName, $sourcePath, $destinationPath, $method, $sha256, $size, $deployedAt);
                    INSERT INTO InstallTransactions
                        (TransactionId, GameId, GameName, ModId, ModName, InstallPath,
                         PreviousRegistryJson, State, StartedAt, UpdatedAt)
                    VALUES
                        ($transactionId, $gameId, $gameName, $modId, $modName, $installPath,
                         $previousRegistry, 'RECOVERY_BLOCKED', $now, $now);
                    """;
                command.Parameters.AddWithValue("$gameId", fixture.Game.Id.ToString("D"));
                command.Parameters.AddWithValue("$modId", fixture.ModId.ToString("D"));
                command.Parameters.AddWithValue("$fileName", deployment.FileName);
                command.Parameters.AddWithValue("$sourcePath", deployment.SourcePath);
                command.Parameters.AddWithValue("$destinationPath", duplicateDestination);
                command.Parameters.AddWithValue("$method", deployment.Method);
                command.Parameters.AddWithValue("$sha256", deployment.Sha256);
                command.Parameters.AddWithValue("$size", deployment.Size);
                command.Parameters.AddWithValue("$deployedAt", now);
                command.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
                command.Parameters.AddWithValue("$gameName", fixture.Game.Name);
                command.Parameters.AddWithValue("$modName", "Orphan fixture");
                command.Parameters.AddWithValue("$installPath", Path.GetFullPath(fixture.Game.InstallPath));
                command.Parameters.AddWithValue(
                    "$previousRegistry",
                    JsonSerializer.Serialize(new[] { deployment, duplicate }));
                command.Parameters.AddWithValue("$now", now);
                await command.ExecuteNonQueryAsync();
            }

            var result = await fixture.Service.RecoverOrphanedDeploymentAsync(
                fixture.Game,
                fixture.ModId,
                fixture.Destination);
            Assert.True(result.Completed, result.Description);

            var startupResults = await fixture.Service.RecoverInterruptedInstallsAsync();

            Assert.Contains(startupResults, recovery =>
                recovery.TransactionId == transactionId && recovery.RollbackCompleted);
            Assert.Equal("original game file", await File.ReadAllTextAsync(fixture.Destination));
            Assert.Empty((await fixture.Service.VerifyDeploymentStateAsync(fixture.Game, [])).Issues);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RecoverOrphanedDeployment_PreservesFileChangedSinceDeployment()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fixture = await CreateOrphanedDeploymentFixtureAsync(root);
            await File.WriteAllTextAsync(fixture.Destination, "user changed game file");

            var result = await fixture.Service.RecoverOrphanedDeploymentAsync(
                fixture.Game,
                fixture.ModId,
                fixture.Destination);

            Assert.False(result.Completed);
            Assert.Contains("różni się", result.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("user changed game file", await File.ReadAllTextAsync(fixture.Destination));
            var issues = await fixture.Service.VerifyDeploymentStateAsync(fixture.Game, []);
            Assert.Contains(issues.Issues, issue => issue.Code == "OrphanDeploymentRegistryEntry");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RecoverOrphanedDeployment_BlocksWhenOriginalBackupIsUnverifiable()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fixture = await CreateOrphanedDeploymentFixtureAsync(root);
            await File.WriteAllTextAsync(fixture.BackupPath, "corrupted backup");

            var result = await fixture.Service.RecoverOrphanedDeploymentAsync(
                fixture.Game,
                fixture.ModId,
                fixture.Destination);

            Assert.False(result.Completed);
            Assert.Contains("kopii oryginału", result.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("deployed mod archive", await File.ReadAllTextAsync(fixture.Destination));
            Assert.Contains(
                (await fixture.Service.VerifyDeploymentStateAsync(fixture.Game, [])).Issues,
                issue => issue.Code == "OrphanDeploymentRegistryEntry");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RecoverOrphanedDeployment_BlocksWhenOriginalBackupIsMissing()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fixture = await CreateOrphanedDeploymentFixtureAsync(root);
            Directory.Delete(fixture.Paths.BackupsDirectory, recursive: true);

            var result = await fixture.Service.RecoverOrphanedDeploymentAsync(
                fixture.Game,
                fixture.ModId,
                fixture.Destination);

            Assert.False(result.Completed);
            Assert.Contains("Nie znaleziono zweryfikowanej kopii", result.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("deployed mod archive", await File.ReadAllTextAsync(fixture.Destination));
            Assert.Contains(
                (await fixture.Service.VerifyDeploymentStateAsync(fixture.Game, [])).Issues,
                issue => issue.Code == "OrphanDeploymentRegistryEntry");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_BackupFailureRollsBackEarlierFilesFromSameInstall()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameDirectory = Path.Combine(root, "FixtureGame");
            Directory.CreateDirectory(gameDirectory);
            var paths = new AppDataPaths(root);
            var archivePath = Path.Combine(root, "MultiFileMod.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                foreach (var fileName in new[] { "first.pak", "second.pak" })
                {
                    var entry = archive.CreateEntry($"MultiFileMod/{fileName}");
                    await using var stream = entry.Open();
                    await stream.WriteAsync(Encoding.UTF8.GetBytes($"MOD_{fileName}"));
                }
            }

            var gameId = Guid.NewGuid();
            var backups = new GameBackupService(paths);
            var backupService = new FailOnSecondGameBackupService(backups);
            var service = new ModLibraryService(
                paths,
                new ModWarehouseService(paths),
                new FakeRelayShield(),
                backupService);
            var imported = await service.ImportAsync(
                gameId,
                "FixtureGame",
                gameDirectory,
                archivePath);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = gameId,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType
            };

            var initialInstall = await service.InstallAsync(mod, gameDirectory);
            var originals = initialInstall.CopiedFiles.ToDictionary(
                path => path,
                path => $"PRIOR_{Path.GetFileName(path)}",
                StringComparer.OrdinalIgnoreCase);
            var firstBackups = new Dictionary<string, string>();
            foreach (var (path, original) in originals)
            {
                var fixtureGame = new Game { Id = gameId, Name = "FixtureGame", InstallPath = gameDirectory };
                firstBackups.Add(await backups.BackupOriginalFileAsync(fixtureGame, path), await File.ReadAllTextAsync(path));
                File.Delete(path);
                await File.WriteAllTextAsync(path, original);
            }

            await Assert.ThrowsAnyAsync<IOException>(() => service.InstallAsync(mod, gameDirectory));

            foreach (var (path, original) in originals)
                Assert.Equal(original, await File.ReadAllTextAsync(path));
            foreach (var (path, contents) in firstBackups)
                Assert.Equal(contents, await File.ReadAllTextAsync(path));
            Assert.Empty(Directory.EnumerateFileSystemEntries(
                Path.Combine(paths.BackupsDirectory, ".relay-install-preimages")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_VerificationFailureBeforeCommitRollsBackInstalledFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameDirectory = Path.Combine(root, "FixtureGame");
            Directory.CreateDirectory(gameDirectory);
            var paths = new AppDataPaths(root);
            var archivePath = Path.Combine(root, "VerifiedInstallMod.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("VerifiedInstallMod/rollback-safe.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync(Encoding.UTF8.GetBytes("MOD_CONTENT"));
            }

            var gameId = Guid.NewGuid();
            var service = new ModLibraryService(
                paths,
                new ModWarehouseService(paths),
                new FakeRelayShield(),
                new GameBackupService(paths));
            var imported = await service.ImportAsync(
                gameId,
                "FixtureGame",
                gameDirectory,
                archivePath);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = gameId,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType
            };

            var exception = await Assert.ThrowsAsync<ModInstallationException>(() =>
                service.InstallAndVerifyAsync(
                    mod,
                    gameDirectory,
                    _ => Task.FromException(new InvalidDataException("Post-install verification failed."))));

            Assert.True(exception.RollbackCompleted);
            Assert.Empty(Directory.EnumerateFiles(
                gameDirectory,
                "rollback-safe.pak",
                SearchOption.AllDirectories));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_RecoversInterruptedInstallAndPreservesUnknownDestinationContents()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var dataDirectory = Path.Combine(gameDirectory, "Data");
            Directory.CreateDirectory(dataDirectory);
            var game = new Game { Name = "FixtureGame", InstallPath = gameDirectory };
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            await games.UpsertAsync(game);

            var restoredDestination = Path.Combine(dataDirectory, "restore.bin");
            var unknownDestination = Path.Combine(dataDirectory, "unknown.bin");
            var newDirectory = Path.Combine(dataDirectory, "New");
            var newDestination = Path.Combine(newDirectory, "fresh.bin");
            Directory.CreateDirectory(newDirectory);
            await File.WriteAllTextAsync(restoredDestination, "DEPLOYED_CONTENT");
            await File.WriteAllTextAsync(unknownDestination, "USER_CHANGED_CONTENT");
            await File.WriteAllTextAsync(newDestination, "DEPLOYED_CONTENT");

            var restorableTransaction = Guid.NewGuid();
            var blockedTransaction = Guid.NewGuid();
            var preimageRoot = Path.Combine(paths.BackupsDirectory, ".relay-install-preimages");
            var restorableFolder = Directory.CreateDirectory(Path.Combine(preimageRoot, $"txn-{restorableTransaction:N}"));
            var blockedFolder = Directory.CreateDirectory(Path.Combine(preimageRoot, $"txn-{blockedTransaction:N}"));
            var digest = Convert.ToHexString(SHA256.HashData("ORIGINAL_CONTENT"u8)).ToLowerInvariant();
            var restoredBackup = Path.Combine(restorableFolder.FullName, digest);
            var unknownBackup = Path.Combine(blockedFolder.FullName, digest);
            await File.WriteAllTextAsync(restoredBackup, "ORIGINAL_CONTENT");
            await File.WriteAllTextAsync(unknownBackup, "ORIGINAL_CONTENT");

            var restorableMod = new Mod
            {
                GameId = game.Id,
                Name = "Restorable",
                Status = "AKTYWNY"
            };
            var blockedMod = new Mod
            {
                GameId = game.Id,
                Name = "Blocked",
                Status = "AKTYWNY"
            };
            var newFileMod = new Mod
            {
                GameId = game.Id,
                Name = "New File",
                Status = "AKTYWNY"
            };
            await mods.UpsertAsync(restorableMod);
            await mods.UpsertAsync(blockedMod);
            await mods.UpsertAsync(newFileMod);

            var newFileTransaction = Guid.NewGuid();
            await InsertInterruptedInstallAsync(
                paths,
                restorableTransaction,
                game,
                restorableMod,
                Path.Combine(root, "restorable-source.bin"),
                restoredDestination,
                restoredBackup,
                "DEPLOYED_CONTENT",
                "ORIGINAL_CONTENT");
            await InsertInterruptedInstallAsync(
                paths,
                blockedTransaction,
                game,
                blockedMod,
                Path.Combine(root, "blocked-source.bin"),
                unknownDestination,
                unknownBackup,
                "DEPLOYED_CONTENT",
                "ORIGINAL_CONTENT");
            await InsertInterruptedInstallAsync(
                paths,
                newFileTransaction,
                game,
                newFileMod,
                Path.Combine(root, "new-file-source.bin"),
                newDestination,
                null,
                "DEPLOYED_CONTENT",
                "",
                originalExisted: false,
                createdDirectories: [newDirectory]);

            var service = new ModLibraryService(
                paths,
                gameRepository: games,
                runningGameDetector: new FakeRunningGameDetector(isRunning: false),
                modRepository: mods);
            var results = await service.RecoverInterruptedInstallsAsync();

            Assert.Equal("ORIGINAL_CONTENT", await File.ReadAllTextAsync(restoredDestination));
            Assert.Equal("USER_CHANGED_CONTENT", await File.ReadAllTextAsync(unknownDestination));
            Assert.False(Directory.Exists(restorableFolder.FullName));
            Assert.Equal("ORIGINAL_CONTENT", await File.ReadAllTextAsync(unknownBackup));
            Assert.False(File.Exists(newDestination));
            Assert.False(Directory.Exists(newDirectory));
            Assert.True(results.Single(result => result.TransactionId == restorableTransaction).RollbackCompleted);
            Assert.False(results.Single(result => result.TransactionId == blockedTransaction).RollbackCompleted);
            Assert.True(results.Single(result => result.TransactionId == newFileTransaction).RollbackCompleted);
            Assert.Contains(
                "nieznaną zawartość",
                results.Single(result => result.TransactionId == blockedTransaction).Description,
                StringComparison.OrdinalIgnoreCase);
            Assert.Equal(
                "BŁĄD",
                (await mods.GetByGameAsync(game.Id)).Single(mod => mod.Id == blockedMod.Id).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RelayShield_DefenderPlatformSearchDoesNotTraverseTemporaryDirectories()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var versionDirectory = Directory.CreateDirectory(Path.Combine(root, "4.18.26100.4-0")).FullName;
            var currentDirectory = Directory.CreateDirectory(Path.Combine(root, "CurrentVersion")).FullName;
            var temporaryDirectory = Directory.CreateDirectory(Path.Combine(root, "Temp", "nested")).FullName;
            var versionExecutable = Path.Combine(versionDirectory, "MpCmdRun.exe");
            var currentExecutable = Path.Combine(currentDirectory, "MpCmdRun.exe");
            File.WriteAllText(versionExecutable, "fixture");
            File.WriteAllText(currentExecutable, "fixture");
            File.WriteAllText(Path.Combine(temporaryDirectory, "MpCmdRun.exe"), "fixture");

            var candidates = RelayShieldService.EnumerateDefenderPlatformCandidates(root).ToArray();

            Assert.Equal(2, candidates.Length);
            Assert.Contains(versionExecutable, candidates);
            Assert.Contains(currentExecutable, candidates);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_StatusAndIsolatedScanResultAreRecorded()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var service = new RelayShieldService(paths);
            var status = await service.GetStatusAsync();

            Assert.False(status.IsAvailable && string.IsNullOrWhiteSpace(status.MpCmdRunPath));

            if (!status.IsAvailable)
            {
                Assert.NotNull(status.ErrorMessage);
                Assert.Empty(await service.GetHistoryAsync());
                return;
            }

            var target = Path.Combine(root, "relay-shield-test.txt");
            await File.WriteAllTextAsync(target, "Relay Shield isolated integration test.");
            var gameId = Guid.NewGuid();
            var modId = Guid.NewGuid();
            var result = await service.ScanAsync(target, gameId: gameId, modId: modId);

            Assert.Equal(target, result.TargetPath);
            Assert.True(result.Sha256.Length is 0 or 64);
            Assert.True(result.ExitCode >= -1);

            var history = await service.GetHistoryAsync();
            Assert.Contains(history, item =>
                item.Id == result.Id && item.GameId == gameId && item.ModId == modId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_RepeatedScansRecordEachModSeparately()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var service = new RelayShieldService(paths);
            var status = await service.GetStatusAsync();
            if (!status.IsAvailable)
                return;

            var target = Path.Combine(root, "repeat-scan.txt");
            await File.WriteAllTextAsync(target, "Benign Relay Shield repeat scan fixture.");
            var gameId = Guid.NewGuid();
            var firstMod = Guid.NewGuid();
            var secondMod = Guid.NewGuid();
            var first = await service.ScanAsync(target, gameId: gameId, modId: firstMod);
            var second = await service.ScanAsync(target, gameId: gameId, modId: secondMod);

            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(firstMod, first.ModId);
            Assert.Equal(secondMod, second.ModId);
            var history = await service.GetHistoryAsync();
            Assert.Contains(history, item => item.Id == first.Id && item.ModId == firstMod);
            Assert.Contains(history, item => item.Id == second.Id && item.ModId == secondMod);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DisableAsync_MissingGameDirectoryDoesNotFailRestore()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var target = Path.Combine(root, "missing-game", "Content", "Paks", "mod.pak");
            var backup = Path.Combine(root, "backups", "20261128-123456-abcdef-mod.pak");
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            await File.WriteAllTextAsync(backup, "original");

            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                Name = "Missing folder mod",
                CopiedFilesJson = JsonSerializer.Serialize(new[] { target }),
                BackupFilesJson = JsonSerializer.Serialize(new[] { backup })
            };

            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var result = await new ModLibraryService(paths).DisableAsync(mod);

            Assert.Equal("WYŁĄCZONY", result.Status);
            Assert.True(File.Exists(backup));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModifiedDeployedFile_IsNotRemovedWithoutUserAcknowledgement()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var pakDirectory = Path.Combine(gameDirectory, "Content", "Paks", "~mods");
            Directory.CreateDirectory(pakDirectory);
            var archivePath = Path.Combine(root, "ModifiedMod.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("ModifiedMod/ModifiedMod.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync("ORIGINAL"u8.ToArray());
            }

            var paths = new AppDataPaths(root);
            var initializer = new SqliteDatabaseInitializer(paths);
            await initializer.InitializeAsync();
            var warehouse = new ModWarehouseService(paths);
            var service = new ModLibraryService(paths, warehouse, new FakeRelayShield());
            var imported = await service.ImportAsync(
                Guid.NewGuid(), "FixtureGame", gameDirectory, archivePath);
            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType
            };
            var installed = await service.InstallAsync(mod, gameDirectory);
            Assert.True(installed.DeploymentFiles.Count > 0);
            var destination = installed.DeploymentFiles[0].DestinationPath;
            await File.WriteAllTextAsync(destination, "UNKNOWN MODIFICATION");

            var disabled = await service.DisableAsync(mod with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = JsonSerializer.Serialize(installed.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(installed.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(installed.DeploymentFiles),
                DeploymentMethod = installed.DeploymentMethod
            });

            Assert.Equal("OSTRZEŻENIE", disabled.Status);
            Assert.True(File.Exists(destination));
            Assert.Contains("Nie usunięto", disabled.ErrorMessage);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_ReusesStableFoldersAndDoesNotDuplicateArchive()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game
            {
                Id = Guid.NewGuid(),
                Name = "Subnautica 2",
                InstallPath = root
            };
            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                Name = "Infinite Oxygen",
                Status = "AKTYWNY",
                Format = "ZIP",
                ModType = "Godot Mod Loader"
            };
            var source = Path.Combine(root, "Infinite Oxygen.zip");
            await File.WriteAllTextAsync(source, "fixture archive");

            var first = await warehouse.StoreArchiveAsync(game, mod, source);
            var second = await warehouse.StoreArchiveAsync(game, mod, source);

            Assert.Equal(first, second);
            Assert.Single(
                Directory.EnumerateDirectories(paths.ModsDirectory),
                path => !Path.GetFileName(path).Equals(
                    ".relay-archive-recovery",
                    StringComparison.OrdinalIgnoreCase));
            Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(first)!,
                "*.zip", SearchOption.TopDirectoryOnly));
            Assert.True(File.Exists(first));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_RestoresMissingArchiveFromIndependentDeduplicatedCopyAfterRestart()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game { Id = Guid.NewGuid(), Name = "Recovery Game", InstallPath = root };
            var firstMod = new Mod { Id = Guid.NewGuid(), GameId = game.Id, Name = "First" };
            var secondMod = new Mod { Id = Guid.NewGuid(), GameId = game.Id, Name = "Second" };
            var source = Path.Combine(root, "shared.zip");
            await File.WriteAllBytesAsync(source, "shared mod archive"u8.ToArray());

            var firstArchive = await warehouse.StoreArchiveAsync(game, firstMod, source);
            var secondArchive = await warehouse.StoreArchiveAsync(game, secondMod, source);
            var recoveryFiles = Directory.EnumerateFiles(
                paths.ModsDirectory,
                "*.archive",
                SearchOption.AllDirectories).ToArray();
            var recoveryFile = Assert.Single(recoveryFiles);
            var expectedHash = Convert.ToHexString(SHA256.HashData("shared mod archive"u8))
                .ToLowerInvariant();
            Assert.Equal(
                expectedHash,
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(recoveryFile))).ToLowerInvariant());
            Assert.False(File.GetAttributes(firstArchive).HasFlag(FileAttributes.ReparsePoint));

            await File.WriteAllBytesAsync(firstArchive, "damaged mod archive"u8.ToArray());
            Assert.Equal(
                expectedHash,
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(recoveryFile))).ToLowerInvariant());
            File.Delete(firstArchive);
            await new ModWarehouseService(paths).RestoreArchiveAsync(game, firstMod with
            {
                ArchivePath = firstArchive
            });

            Assert.Equal("shared mod archive", await File.ReadAllTextAsync(firstArchive));
            Assert.True(File.Exists(secondArchive));
            Assert.Empty(await new ModWarehouseService(paths).VerifyArchivesAsync(
                game,
                [firstMod with { ArchivePath = firstArchive }, secondMod with { ArchivePath = secondArchive }]));

            var firstDeletion = warehouse.StageDeleteMod(game, firstMod);
            Assert.NotNull(firstDeletion);
            warehouse.CommitStagedModDeletion(firstDeletion);
            Assert.True(File.Exists(recoveryFile));
            var secondDeletion = warehouse.StageDeleteMod(game, secondMod);
            Assert.NotNull(secondDeletion);
            warehouse.CommitStagedModDeletion(secondDeletion);
            Assert.True(File.Exists(recoveryFile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(".relay-archive-manifest.json")]
    [InlineData(".relay-manifest.json")]
    public async Task ModWarehouse_DeletionPreservesRecoveryCopiesWhenAnotherManifestIsMissing(string missingManifest)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game { Name = "Recovery safety", InstallPath = root };
            var selected = new Mod { GameId = game.Id, Name = "Selected" };
            var retained = new Mod { GameId = game.Id, Name = "Retained" };
            var selectedSource = Path.Combine(root, "selected.zip");
            var retainedSource = Path.Combine(root, "retained.zip");
            await File.WriteAllTextAsync(selectedSource, "selected");
            await File.WriteAllTextAsync(retainedSource, "retained");
            await warehouse.StoreArchiveAsync(game, selected, selectedSource);
            var retainedArchive = await warehouse.StoreArchiveAsync(game, retained, retainedSource);
            var retainedHash = Convert.ToHexString(SHA256.HashData("retained"u8)).ToLowerInvariant();
            var retainedRecovery = Path.Combine(paths.ModsDirectory, ".relay-archive-recovery", retainedHash + ".archive");
            File.Delete(Path.Combine(Path.GetDirectoryName(retainedArchive)!, missingManifest));

            var staged = warehouse.StageDeleteMod(game, selected);
            Assert.NotNull(staged);
            warehouse.CommitStagedModDeletion(staged);

            Assert.True(File.Exists(retainedArchive));
            Assert.True(File.Exists(retainedRecovery));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_RemovesOnlyVerifiedSupersededArchive()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game { Id = Guid.NewGuid(), Name = "Update Game", InstallPath = root };
            var mod = new Mod { Id = Guid.NewGuid(), GameId = game.Id, Name = "Update Mod" };
            var oldSource = Path.Combine(root, "mod-old.zip");
            var newSource = Path.Combine(root, "mod-new.zip");
            await File.WriteAllBytesAsync(oldSource, "old archive"u8.ToArray());
            await File.WriteAllBytesAsync(newSource, "new archive"u8.ToArray());

            var oldArchive = await warehouse.StoreArchiveAsync(game, mod, oldSource);
            var newArchive = await warehouse.StoreArchiveAsync(game, mod, newSource);
            var oldHash = Convert.ToHexString(SHA256.HashData("old archive"u8)).ToLowerInvariant();
            var oldRecoveryCopy = Path.Combine(paths.ModsDirectory, ".relay-archive-recovery", oldHash + ".archive");

            await warehouse.RemoveArchiveAsync(
                game,
                mod with { ArchivePath = newArchive },
                oldArchive,
                oldHash);

            Assert.False(File.Exists(oldArchive));
            Assert.True(File.Exists(newArchive));
            Assert.False(File.Exists(oldRecoveryCopy));
            Assert.Empty(await warehouse.VerifyArchivesAsync(
                game,
                [mod with { ArchivePath = newArchive }]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => warehouse.RemoveArchiveAsync(
                game,
                mod with { ArchivePath = newArchive },
                newArchive,
                Convert.ToHexString(SHA256.HashData("new archive"u8)).ToLowerInvariant()));

            var backupDirectory = Path.Combine(root, "backups");
            Directory.CreateDirectory(backupDirectory);
            var previousVersionBackup = Path.Combine(backupDirectory, Path.GetFileName(oldArchive));
            await File.WriteAllBytesAsync(previousVersionBackup, "old archive"u8.ToArray());
            Assert.Equal(
                oldArchive,
                await warehouse.StoreArchiveAsync(
                    game,
                    mod with { ArchivePath = newArchive },
                    previousVersionBackup));
            Assert.Equal("old archive", await File.ReadAllTextAsync(oldArchive));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_RecoveryCleanupFailureDoesNotRestoreDeletedArchiveRecord()
    {
        var root = CreateTemporaryDirectory();
        string? readOnlyRecoveryCopy = null;
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game { Id = Guid.NewGuid(), Name = "Update Game", InstallPath = root };
            var mod = new Mod { Id = Guid.NewGuid(), GameId = game.Id, Name = "Update Mod" };
            var oldSource = Path.Combine(root, "mod-old.zip");
            var newSource = Path.Combine(root, "mod-new.zip");
            await File.WriteAllBytesAsync(oldSource, "old archive"u8.ToArray());
            await File.WriteAllBytesAsync(newSource, "new archive"u8.ToArray());

            var oldArchive = await warehouse.StoreArchiveAsync(game, mod, oldSource);
            var newArchive = await warehouse.StoreArchiveAsync(game, mod, newSource);
            var oldHash = Convert.ToHexString(SHA256.HashData("old archive"u8)).ToLowerInvariant();
            readOnlyRecoveryCopy = Path.Combine(
                paths.ModsDirectory,
                ".relay-archive-recovery",
                new string('a', 64) + ".archive");
            await File.WriteAllTextAsync(readOnlyRecoveryCopy, "unreferenced recovery copy");
            File.SetAttributes(readOnlyRecoveryCopy, FileAttributes.ReadOnly);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => warehouse.RemoveArchiveAsync(
                game,
                mod with { ArchivePath = newArchive },
                oldArchive,
                oldHash));

            Assert.False(File.Exists(oldArchive));
            Assert.True(File.Exists(newArchive));
            Assert.Empty(await warehouse.VerifyArchivesAsync(
                game,
                [mod with { ArchivePath = newArchive }]));
        }
        finally
        {
            if (readOnlyRecoveryCopy is not null && File.Exists(readOnlyRecoveryCopy))
                File.SetAttributes(readOnlyRecoveryCopy, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_RecoveryCleanupFailurePreservesStagedModForRollback()
    {
        var root = CreateTemporaryDirectory();
        string? readOnlyRecoveryCopy = null;
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game { Id = Guid.NewGuid(), Name = "Delete Game", InstallPath = root };
            var mod = new Mod { Id = Guid.NewGuid(), GameId = game.Id, Name = "Delete Mod" };
            var source = Path.Combine(root, "mod.zip");
            await File.WriteAllBytesAsync(source, "mod archive"u8.ToArray());
            var archive = await warehouse.StoreArchiveAsync(game, mod, source);
            readOnlyRecoveryCopy = Path.Combine(
                paths.ModsDirectory,
                ".relay-archive-recovery",
                new string('b', 64) + ".archive");
            await File.WriteAllTextAsync(readOnlyRecoveryCopy, "unreferenced recovery copy");
            File.SetAttributes(readOnlyRecoveryCopy, FileAttributes.ReadOnly);

            var staged = warehouse.StageDeleteMod(game, mod);
            Assert.NotNull(staged);
            Assert.Throws<UnauthorizedAccessException>(() => warehouse.CommitStagedModDeletion(staged));

            Assert.True(Directory.Exists(staged.StagedPath));
            warehouse.RestoreStagedModDeletion(staged);
            Assert.True(File.Exists(archive));
            Assert.Empty(await warehouse.VerifyArchivesAsync(game, [mod with { ArchivePath = archive }]));
        }
        finally
        {
            if (readOnlyRecoveryCopy is not null && File.Exists(readOnlyRecoveryCopy))
                File.SetAttributes(readOnlyRecoveryCopy, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_PartialStagedDeletionReportsPendingCleanup()
    {
        var root = CreateTemporaryDirectory();
        FileStream? lockedFile = null;
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game { Id = Guid.NewGuid(), Name = "Locked Delete Game", InstallPath = root };
            var mod = new Mod { Id = Guid.NewGuid(), GameId = game.Id, Name = "Locked Delete Mod" };
            var source = Path.Combine(root, "mod.zip");
            await File.WriteAllBytesAsync(source, "verified mod archive"u8.ToArray());
            await warehouse.StoreArchiveAsync(game, mod, source);
            var staged = warehouse.StageDeleteMod(game, mod);
            Assert.NotNull(staged);

            var lockedPath = Path.Combine(staged.StagedPath, "zz-locked.txt");
            await File.WriteAllTextAsync(lockedPath, "hold deletion open");
            lockedFile = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None);

            var result = warehouse.CommitStagedModDeletion(staged);

            lockedFile.Dispose();
            lockedFile = null;
            Assert.False(result.CleanupCompleted);
            Assert.Contains("sprzątanie", result.CleanupWarning, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(staged.StagedPath));
            Assert.True(File.Exists(Path.Combine(
                paths.ModsDirectory,
                ".relay-archive-recovery",
                Convert.ToHexString(SHA256.HashData("verified mod archive"u8)).ToLowerInvariant() + ".archive")));
            var replacementFolder = warehouse.EnsureModFolder(game, mod);
            Assert.NotEqual(staged.StagedPath, replacementFolder);
        }
        finally
        {
            lockedFile?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_ReportsCorruptArchiveAndNeverOverwritesCorruptRecoveryCopy()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game { Id = Guid.NewGuid(), Name = "Corrupt Storage Game", InstallPath = root };
            var mod = new Mod { Id = Guid.NewGuid(), GameId = game.Id, Name = "Corrupt Storage Mod" };
            var source = Path.Combine(root, "mod.zip");
            await File.WriteAllBytesAsync(source, "original archive"u8.ToArray());
            var archive = await warehouse.StoreArchiveAsync(game, mod, source);
            var storedMod = mod with { ArchivePath = archive };
            var recovery = Assert.Single(Directory.EnumerateFiles(
                paths.ModsDirectory,
                "*.archive",
                SearchOption.AllDirectories));

            await File.WriteAllBytesAsync(archive, "changed archive!"u8.ToArray());
            var archiveIssues = await warehouse.VerifyArchivesAsync(game, [storedMod]);
            Assert.Contains(archiveIssues, issue => issue.Code == "ModArchiveFileChanged");

            await File.WriteAllBytesAsync(recovery, "corrupt recovery"u8.ToArray());
            var damagedRecoveryBytes = await File.ReadAllBytesAsync(recovery);
            await Assert.ThrowsAnyAsync<IOException>(() => warehouse.StoreArchiveAsync(game, mod, source));
            Assert.Equal(damagedRecoveryBytes, await File.ReadAllBytesAsync(recovery));
            await Assert.ThrowsAnyAsync<IOException>(() => warehouse.RestoreArchiveAsync(game, storedMod));
            Assert.Equal("changed archive!", await File.ReadAllTextAsync(archive));
            var recoveryIssues = await warehouse.VerifyArchivesAsync(game, [storedMod]);
            Assert.Contains(recoveryIssues, issue => issue.Code == "ModArchiveRecoveryCopyChanged");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_DoesNotBlessArchiveChangedAgainstCurrentIdentityFingerprint()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game { Id = Guid.NewGuid(), Name = "Fingerprint Game", InstallPath = root };
            var archive = Path.Combine(root, "fingerprint.zip");
            await File.WriteAllBytesAsync(archive, "changed archive"u8.ToArray());
            var info = new FileInfo(archive);
            var modId = Guid.NewGuid();
            var mod = new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "Fingerprint Mod",
                ArchivePath = archive,
                Identity = new ModIdentity
                {
                    RelayModId = modId,
                    GameId = game.Id,
                    ContentSha256 = string.Empty,
                    ArchiveSha256 = Convert.ToHexString(SHA256.HashData("original archive"u8))
                        .ToLowerInvariant(),
                    WorkContentSignature = string.Empty,
                    AnalyzedArchiveSize = info.Length,
                    AnalyzedArchiveLastWriteUtc = new DateTimeOffset(
                        info.LastWriteTimeUtc,
                        TimeSpan.Zero)
                }
            };

            await Assert.ThrowsAsync<IOException>(() =>
                warehouse.StoreArchiveAsync(game, mod, archive));

            Assert.False(Directory.Exists(paths.ModsDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_MigrationKeepsMetadataAndLeavesOldArchive()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var warehouse = new ModWarehouseService(paths);
            var game = new Game
            {
                Id = Guid.NewGuid(),
                Name = "Subnautica 2",
                InstallPath = root
            };
            var oldArchive = Path.Combine(root, "old-mod.zip");
            await File.WriteAllTextAsync(oldArchive, "preserve me");
            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                Name = "Infinite Oxygen",
                ArchivePath = oldArchive,
                Status = "AKTYWNY",
                Format = "ZIP",
                ModType = "Godot Mod Loader",
                ErrorMessage = "keep metadata"
            };

            var migrated = await warehouse.MigrateAsync([game], [mod]);

            Assert.True(migrated.ContainsKey(mod.Id));
            Assert.NotEqual(oldArchive, migrated[mod.Id]);
            Assert.True(File.Exists(oldArchive));
            Assert.True(File.Exists(migrated[mod.Id]));
            Assert.Equal("AKTYWNY", mod.Status);
            Assert.Equal("keep metadata", mod.ErrorMessage);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModWarehouse_MigrationIndexesExistingAndNewModFolders()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var warehouse = new ModWarehouseService(new AppDataPaths(root));
            var game = new Game
            {
                Id = Guid.NewGuid(),
                Name = "Warehouse scale fixture",
                InstallPath = root
            };
            var gameFolder = warehouse.EnsureGameFolder(game);
            var legacyFolder = Path.Combine(gameFolder, "legacy-mod-folder");
            Directory.CreateDirectory(legacyFolder);
            var legacyMod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                Name = "Renamed legacy mod",
                ArchivePath = Path.Combine(root, "legacy-mod.zip")
            };
            await File.WriteAllTextAsync(legacyMod.ArchivePath, "legacy");
            await File.WriteAllTextAsync(
                Path.Combine(legacyFolder, ".relay-manifest.json"),
                JsonSerializer.Serialize(new { GameId = game.Id, ModId = legacyMod.Id }));

            var mods = new List<Mod> { legacyMod };
            for (var index = 0; index < 1000; index++)
            {
                var archivePath = Path.Combine(root, $"synthetic-{index:D4}.zip");
                await File.WriteAllTextAsync(archivePath, $"archive {index}");
                mods.Add(new Mod
                {
                    Id = Guid.NewGuid(),
                    GameId = game.Id,
                    Name = $"Synthetic mod {index:D4}",
                    ArchivePath = archivePath
                });
            }

            var migrated = await warehouse.MigrateAsync([game], mods);

            Assert.Equal(mods.Count, migrated.Count);
            Assert.Equal(
                mods.Count,
                Directory.EnumerateDirectories(gameFolder).Count());
            Assert.True(File.Exists(Path.Combine(legacyFolder, ".relay-manifest.json")));
            var manifestIds = Directory.EnumerateDirectories(gameFolder)
                .Select(directory => Path.Combine(directory, ".relay-manifest.json"))
                .Where(File.Exists)
                .Select(path => JsonDocument.Parse(File.ReadAllText(path)))
                .Select(document =>
                {
                    using (document)
                        return Guid.Parse(document.RootElement.GetProperty("ModId").GetString()!);
                })
                .ToArray();
            Assert.Equal(mods.Count, manifestIds.Distinct().Count());
            Assert.Equal(mods.Select(mod => mod.Id).ToHashSet(), manifestIds.ToHashSet());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_UnityExeRecognizesRuntimeArchitectureAndVersion()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var exe = Path.Combine(root, "Fixture.exe");
            await WriteValidPeExecutableAsync(
                exe,
                Encoding.Unicode.GetBytes(
                    "UnityMain UnityPlayer.dll Unity Technologies 2022.3.62f1 mono_jit_init"));

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("UN", result.Status);
            Assert.Equal("Unity 2022.3.62f1", result.EngineName);
            Assert.True(result.UnityScore >= 100);
            Assert.Equal("x64", result.Architecture);
            Assert.Equal(exe, result.DetectedExecutablePath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_ReportsVersionFromHighestScoringUnityExecutable()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var helper = Path.Combine(root, "Helper.exe");
            var game = Path.Combine(root, "Game.exe");
            await WriteValidPeExecutableAsync(
                helper,
                Encoding.Unicode.GetBytes("UnityPlayer.dll 2020.1.1 " + new string('x', 8192)));
            await WriteValidPeExecutableAsync(
                game,
                Encoding.Unicode.GetBytes("UnityMain UnityPlayer.dll 2022.3.8"));

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal(game, result.DetectedExecutablePath);
            Assert.Equal("Unity 2022.3.8", result.EngineName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedLoaderPreparation_RejectsManifestForDifferentGameBeforeDownloading()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            var installPath = Path.Combine(root, "SelectedGame");
            Directory.CreateDirectory(installPath);
            var archivePath = Path.Combine(root, "plugin.zip");
            await File.WriteAllTextAsync(archivePath, "fixture");
            var workDirectory = Path.Combine(root, "_work");
            Directory.CreateDirectory(Path.Combine(workDirectory, "BepInEx", "plugins"));
            await File.WriteAllTextAsync(
                Path.Combine(workDirectory, "manifest.json"),
                """{"loader":"BepInEx","game":"DifferentGame","runtime":"Mono"}""");
            await File.WriteAllTextAsync(
                Path.Combine(workDirectory, "BepInEx", "plugins", "Plugin.dll"),
                "fixture");
            var engineDetector = new FixedGameEngineDetector(new EngineDetectionResult
            {
                EngineName = "Unity 2022.3",
                Score = 100,
                Status = "UN",
                UnityRuntime = "Mono",
                Architecture = "x64",
                EngineVersion = "2022.3"
            });
            var service = new ModLoaderService(
                paths,
                engineDetector,
                new ModLibraryService(paths, engineDetector: engineDetector),
                new SqliteModRepository(paths),
                new ModWarehouseService(paths),
                new ModShieldResults(paths),
                new FakeRunningGameDetector(false),
                new HttpClient(new UnexpectedRequestHandler()));
            var game = new Game
            {
                Name = "SelectedGame",
                InstallPath = installPath
            };
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Plugin",
                ArchivePath = archivePath,
                ModType = "BepInEx Plugin"
            };

            var result = await service.PrepareInstallAsync(game, mod);

            Assert.True(result.IsLoaderMod);
            Assert.Null(result.Plan);
            Assert.Contains("DifferentGame", result.ErrorMessage);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedLoaderInstallation_RejectsChangedWorkingFilesBeforeDeployment()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            var gameDirectory = Directory.CreateDirectory(Path.Combine(root, "Game")).FullName;
            var archivePath = Path.Combine(root, "loader.zip");
            await File.WriteAllTextAsync(archivePath, "Synthetic archive placeholder");
            var workDirectory = Directory.CreateDirectory(
                Path.Combine(root, "_work", "loader")).FullName;
            var workFile = Path.Combine(workDirectory, "fixture.txt");
            await File.WriteAllTextAsync(workFile, "Reviewed content");
            Exception? editError = null;
            var shield = new FakeRelayShield(actualHashes: true, afterScan: _ =>
            {
                if (OperatingSystem.IsWindows())
                    editError = Record.Exception(() => File.WriteAllText(workFile, "New fixture content"));
                File.WriteAllText(Path.Combine(workDirectory, "added.txt"), "Additional fixture");
            });
            var library = new ModLibraryService(paths, relayShield: shield);
            var mod = new Mod
            {
                GameId = Guid.NewGuid(),
                Name = "Synthetic managed loader",
                ArchivePath = archivePath,
                Format = "ZIP",
                ModType = "Relay Managed Loader: BepInEx"
            };

            var error = await Assert.ThrowsAsync<ModInstallationException>(
                () => library.InstallManagedLoaderAsync(mod, gameDirectory, []));

            Assert.Contains("zmienił się po skanowaniu SHIELD", error.Message);
            if (OperatingSystem.IsWindows())
            {
                Assert.IsAssignableFrom<IOException>(editError);
                Assert.Equal("Reviewed content", await File.ReadAllTextAsync(workFile));
            }
            Assert.True(error.RollbackCompleted);
            Assert.Empty(Directory.EnumerateFiles(gameDirectory));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedLoaderUpdate_PrunesOnlyRetiredPathsThatDoNotNeedFileChanges()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            var installPath = Directory.CreateDirectory(Path.Combine(root, "Game")).FullName;
            var manualPath = Path.Combine(installPath, "manual.txt");
            await File.WriteAllTextAsync(manualPath, "Existing manual content");
            var archive = Path.Combine(root, "first.zip");
            await File.WriteAllTextAsync(archive, "Synthetic package");
            var firstWork = Directory.CreateDirectory(Path.Combine(root, "_work", "first")).FullName;
            await File.WriteAllTextAsync(Path.Combine(firstWork, "manual.txt"), "Existing manual content");
            await File.WriteAllTextAsync(Path.Combine(firstWork, "retired.txt"), "First release");
            var mod = new Mod
            {
                GameId = Guid.NewGuid(),
                Name = "Fixture loader",
                ArchivePath = archive,
                ModType = "Relay Managed Loader: BepInEx"
            };
            var library = new ModLibraryService(paths, relayShield: new FakeRelayShield(actualHashes: true));
            var first = await library.InstallManagedLoaderAsync(mod, installPath, []);
            Assert.Equal("AKTYWNY", first.Status);

            var nextArchive = Path.Combine(root, "next.zip");
            await File.WriteAllTextAsync(nextArchive, "Synthetic update");
            var nextWork = Directory.CreateDirectory(Path.Combine(root, "_work", "next")).FullName;
            await File.WriteAllTextAsync(Path.Combine(nextWork, "current.txt"), "Second release");
            var next = mod with { ArchivePath = nextArchive };
            var retiredPath = Path.Combine(installPath, "retired.txt");
            var currentPath = Path.Combine(installPath, "current.txt");
            await Assert.ThrowsAsync<ModInstallationException>(() =>
                library.InstallManagedLoaderAsync(next, installPath, []));
            Assert.Equal("First release", await File.ReadAllTextAsync(retiredPath));
            Assert.False(File.Exists(currentPath));

            File.Delete(retiredPath);
            var updated = await library.InstallManagedLoaderAsync(next, installPath, []);
            Assert.Equal("AKTYWNY", updated.Status);
            Assert.Equal("Existing manual content", await File.ReadAllTextAsync(manualPath));
            Assert.Equal("Second release", await File.ReadAllTextAsync(currentPath));
            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT DestinationPath FROM DeploymentRegistry WHERE ModId = $modId;";
            command.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(currentPath, reader.GetString(0));
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_UnityIl2CppFallbackRecognizesMetadataAndArchitecture()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var data = Path.Combine(root, "Fixture_Data");
            var metadata = Path.Combine(data, "il2cpp_data", "Metadata");
            Directory.CreateDirectory(metadata);
            var gameAssembly = Path.Combine(root, "GameAssembly.dll");
            await File.WriteAllBytesAsync(gameAssembly, new byte[128 * 1024]);

            var metadataBytes = new byte[64];
            Binary.WriteUInt32(metadataBytes, 0, 1);
            Binary.WriteUInt32(metadataBytes, 4, 64);
            await File.WriteAllBytesAsync(Path.Combine(metadata, "global-metadata.dat"), metadataBytes);

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("UN", result.Status);
            Assert.Equal("IL2CPP", result.UnityRuntime);
            Assert.True(result.UnityScore >= 100);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_UnityMonoFallbackRecognizesManagedFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var managed = Path.Combine(root, "Fixture_Data", "Managed");
            Directory.CreateDirectory(managed);
            await File.WriteAllBytesAsync(
                Path.Combine(managed, "Assembly-CSharp.dll"),
                new byte[128]);
            await File.WriteAllBytesAsync(
                Path.Combine(managed, "UnityEngine.CoreModule.dll"),
                new byte[128]);

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("UN", result.Status);
            Assert.Equal("Mono", result.UnityRuntime);
            Assert.True(result.UnityScore >= 70);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_IsolatedScoreMatrixUNUEandGE()
    {
        var unknownRoot = CreateTemporaryDirectory();
        var deepRoot = CreateTemporaryDirectory();
        var recognizedRoot = CreateTemporaryDirectory();
        var confirmedRoot = CreateTemporaryDirectory();
        var unrealRoot = CreateTemporaryDirectory();
        var godotRoot = CreateTemporaryDirectory();
        try
        {
            var deepData = Path.Combine(deepRoot, "Fixture_Data");
            var streaming = Path.Combine(deepData, "StreamingAssets");
            Directory.CreateDirectory(streaming);
            await File.WriteAllTextAsync(
                Path.Combine(deepRoot, "UnityCrashHandler64.exe"),
                "fixture");

            var recognizedData = Path.Combine(recognizedRoot, "Fixture_Data");
            var recognizedManaged = Path.Combine(recognizedData, "Managed");
            Directory.CreateDirectory(recognizedManaged);
            await File.WriteAllBytesAsync(
                Path.Combine(recognizedManaged, "Assembly-CSharp.dll"),
                new byte[128]);
            await File.WriteAllBytesAsync(
                Path.Combine(recognizedData, "resources.assets"),
                new byte[128]);

            var confirmedExe = Path.Combine(confirmedRoot, "UnityPlayer.dll");
            await WriteValidPeExecutableAsync(
                confirmedExe,
                Encoding.Unicode.GetBytes("UnityPlayer.dll 2023.2.20f1"));

            var unrealExe = Path.Combine(unrealRoot, "Game-Win64-Shipping.exe");
            await WriteValidPeExecutableAsync(
                unrealExe,
                Encoding.ASCII.GetBytes("+++UE5+Release-5.4.1 /Script/Engine"));

            var godotExe = Path.Combine(godotRoot, "Game.exe");
            await WriteValidPeExecutableAsync(
                godotExe,
                Encoding.Unicode.GetBytes("Godot Engine v4.4 GodotSharp GDScript"));

            var unknown = await new GameEngineDetector().DetectAsync(unknownRoot);
            var deep = await new GameEngineDetector().DetectAsync(deepRoot);
            var recognized = await new GameEngineDetector().DetectAsync(recognizedRoot);
            var confirmed = await new GameEngineDetector().DetectAsync(confirmedRoot);
            var unreal = await new GameEngineDetector().DetectAsync(unrealRoot);
            var godot = await new GameEngineDetector().DetectAsync(godotRoot);

            Assert.Equal("NK", unknown.Status);
            Assert.Equal(0, unknown.UnityScore);

            Assert.True(deep.UnityScore is >= 40 and < 70);
            Assert.Equal("NK", deep.Status);
            Assert.True(deep.DeepScanRequired);

            Assert.True(recognized.UnityScore is >= 70 and < 100);
            Assert.Equal("UN", recognized.Status);

            Assert.True(confirmed.UnityScore >= 100);
            Assert.Equal("UN", confirmed.Status);
            Assert.Equal("x64", confirmed.Architecture);
            Assert.Equal("Unity 2023.2.20f1", confirmed.EngineName);

            Assert.Equal("UE", unreal.Status);
            Assert.Contains("Unreal Engine 5", unreal.EngineName);

            Assert.Equal("GE", godot.Status);
            Assert.Equal("Godot Engine 4.x", godot.EngineName);
        }
        finally
        {
            Directory.Delete(unknownRoot, recursive: true);
            Directory.Delete(deepRoot, recursive: true);
            Directory.Delete(recognizedRoot, recursive: true);
            Directory.Delete(confirmedRoot, recursive: true);
            Directory.Delete(unrealRoot, recursive: true);
            Directory.Delete(godotRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_GodotExeScanAsciiAndUtf16ReturnsGE()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var exe = Path.Combine(root, "Game.exe");
            await WriteValidPeExecutableAsync(
                exe,
                Encoding.Unicode.GetBytes(
                    "Godot Engine v4.4 GodotSharp GDScript GDExtension godotengine.org"));

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("GE", result.Status);
            Assert.Equal("Godot Engine 4.x", result.EngineName);
            Assert.True(result.GodotScore >= 70);
            Assert.True(result.GodotScore - result.UnrealScore >= 30);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_GodotExeUnverifiedGDPCDoesNotBecomeStrongEvidence()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var exe = Path.Combine(root, "Game.exe");
            await WriteValidPeExecutableAsync(exe, Encoding.ASCII.GetBytes("GDPC"));

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.True(result.GodotScore is >= 5 and < 70);
            Assert.Equal("NK", result.Status);
            Assert.Equal("Unknown Engine", result.EngineName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_ExeScanDoesNotMisclassifyGodotExecutable()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var exe = Path.Combine(root, "Game.exe");
            await WriteValidPeExecutableAsync(exe, Encoding.ASCII.GetBytes("Godot Engine"));
            var pck = new byte[32];
            Encoding.ASCII.GetBytes("GDPC").CopyTo(pck, 0);
            Binary.WriteUInt32(pck, 4, 2);
            Binary.WriteUInt32(pck, 8, 4);
            Binary.WriteUInt32(pck, 12, 3);
            Binary.WriteUInt32(pck, 16, 1);
            await File.WriteAllBytesAsync(Path.Combine(root, "game.pck"), pck);

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("GE", result.Status);
            Assert.Equal("Godot Engine 4.x", result.EngineName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_UEReleaseMarkerAndDuplicateRulesCountOnce()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var win64 = Path.Combine(root, "nested", "Game", "Binaries", "Win64");
            var engineWin64 = Path.Combine(root, "Engine", "Binaries", "Win64");
            Directory.CreateDirectory(win64);
            Directory.CreateDirectory(engineWin64);
            await File.WriteAllBytesAsync(
                Path.Combine(win64, "Fixture-Win64-Shipping.exe"),
                Encoding.UTF8.GetBytes("fixture ++UE5+Release fixture"));
            await File.WriteAllTextAsync(
                Path.Combine(engineWin64, "UnrealCEFSubProcess.exe"),
                "fixture");
            await File.WriteAllTextAsync(
                Path.Combine(engineWin64, "CrashReportClient.exe"),
                "fixture");

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.True(result.Score >= 60);
            Assert.Equal("UE", result.Status);
            Assert.Equal(110, result.Score);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_GodotPckAndProjectFileReturnsGE()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var pck = new byte[32];
            Encoding.ASCII.GetBytes("GDPC").CopyTo(pck, 0);
            Binary.WriteUInt32(pck, 4, 2);
            Binary.WriteUInt32(pck, 8, 4);
            Binary.WriteUInt32(pck, 12, 3);
            Binary.WriteUInt32(pck, 16, 1);
            await File.WriteAllBytesAsync(Path.Combine(root, "game.pck"), pck);
            await File.WriteAllTextAsync(Path.Combine(root, "project.godot"),
                "[application]\nconfig_version=5\n");

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("GE", result.Status);
            Assert.Equal("Godot Engine 4.x", result.EngineName);
            Assert.True(result.GodotScore >= 100);
            Assert.True(result.GodotScore - result.UnrealScore >= 30);

            var testRoot = Environment.GetEnvironmentVariable("RELAY_TEST_DATA_ROOT");
            Assert.False(string.IsNullOrWhiteSpace(testRoot));
            Assert.True(Directory.Exists(Path.Combine(testRoot!, "EngineDetectionCache")));
            Assert.True(File.Exists(Path.Combine(testRoot!, "logs", "engine-detection.log")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_GodotPckEmbeddedInExeIsRecognized()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var exe = new byte[128 * 1024];
            var pck = new byte[32];
            Encoding.ASCII.GetBytes("GDPC").CopyTo(pck, 0);
            Binary.WriteUInt32(pck, 4, 2);
            Binary.WriteUInt32(pck, 8, 3);
            Binary.WriteUInt32(pck, 12, 5);
            Binary.WriteUInt32(pck, 16, 2);
            pck.CopyTo(exe, 65536);
            await File.WriteAllBytesAsync(Path.Combine(root, "game.exe"), exe);

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("GE", result.Status);
            Assert.Equal("Godot Engine 3.x", result.EngineName);
            Assert.True(result.GodotScore >= 100);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_AmbiguousUEAndGodotReturnsUnknownWithDeepScan()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "project.godot"),
                "[application]\nconfig_version=5\n");
            var binaries = Path.Combine(root, "Game", "Binaries", "Win64");
            Directory.CreateDirectory(binaries);
            await File.WriteAllTextAsync(
                Path.Combine(binaries, "Game-Win64-Shipping.exe"),
                "binary ++UE5+Release-5.4.0");

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("NK", result.Status);
            Assert.Equal("Unknown Engine", result.EngineName);
            Assert.True(result.DeepScanRequired);
            Assert.True(result.UnrealScore >= 60);
            Assert.True(result.GodotScore >= 70);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_UnknownWithoutStrongGodotEvidenceReturnsNK()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "scripts.gd"), "extends Node");
            await File.WriteAllTextAsync(Path.Combine(root, "scene.tscn"), "[node]");

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("NK", result.Status);
            Assert.Equal("Unknown Engine", result.EngineName);
            Assert.True(result.GodotScore < 40);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_IgnoresModAndBackupFolders()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var ignored = Path.Combine(root, "Mods", "Backup");
            Directory.CreateDirectory(ignored);
            await File.WriteAllTextAsync(Path.Combine(ignored, "project.godot"),
                "[application]\nconfig_version=5\n");

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("NK", result.Status);
            Assert.Equal(0, result.GodotScore);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_UnknownEngineWithoutUnrealEvidenceReturnsNK()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "UnityPlayer.dll"), "Unity");
            await File.WriteAllTextAsync(Path.Combine(root, "game.exe"), "No Unreal marker");

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("NK", result.Status);
            Assert.True(result.Score < 60);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameRepository_PersistsEngineScoreAndName()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var repository = new SqliteGameRepository(paths);
            var game = new Game
            {
                Name = "UE Fixture",
                InstallPath = root,
                EngineName = "Unreal Engine 5",
                EngineScore = 60,
                EngineStatus = "UE"
            };

            await repository.UpsertAsync(game);
            var loaded = Assert.Single(await repository.GetAllAsync());

            Assert.Equal("Unreal Engine 5", loaded.EngineName);
            Assert.Equal(60, loaded.EngineScore);
            Assert.Equal("UE", loaded.EngineStatus);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EngineDetection_FindsNestedUE4ShippingExeAndPakFooter()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameDirectory = Path.Combine(root, "OlderProject", "Binaries", "Win64");
            var paksDirectory = Path.Combine(root, "OlderProject", "Content", "Paks");
            Directory.CreateDirectory(gameDirectory);
            Directory.CreateDirectory(paksDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(gameDirectory, "ActualGameName-Win64-Shipping.exe"),
                "binary\0++UE4+Release-4.27-C\0");

            await using (var pakStream = File.Create(Path.Combine(paksDirectory, "Game.pak")))
            {
                await pakStream.WriteAsync(new byte[64]);
                pakStream.Seek(-4, SeekOrigin.End);
                await pakStream.WriteAsync(new byte[] { 0xE1, 0x12, 0x6F, 0x5A });
            }

            var result = await new GameEngineDetector().DetectAsync(root);

            Assert.Equal("UE", result.Status);
            Assert.True(result.Score >= 60);
            Assert.Equal("Unreal Engine 4", result.EngineName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(4L, 10, 3)]
    [InlineData(100L, 1, 1)]
    public async Task NestedArchiveExtractionEnforcesAggregateBudgetAndCleansPartialResults(
        long maximumExpandedBytes,
        int maximumEntries,
        int payloadBytes)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var workDirectory = Path.Combine(root, "work");
            Directory.CreateDirectory(workDirectory);
            foreach (var name in new[] { "first.zip", "second.zip" })
            {
                using var archive = ZipFile.Open(Path.Combine(workDirectory, name), ZipArchiveMode.Create);
                await using var entry = archive.CreateEntry("payload.txt").Open();
                await entry.WriteAsync(new byte[payloadBytes]);
            }

            var budget = new ModLibraryService.NestedArchiveExtractionBudget(
                maximumExpandedBytes,
                maximumEntries);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ModLibraryService.ExtractNestedArchivesAsync(
                    workDirectory,
                    CancellationToken.None,
                    budget));

            var nestedDirectory = Path.Combine(workDirectory, "_nested");
            Assert.True(Directory.Exists(nestedDirectory));
            Assert.Empty(Directory.EnumerateDirectories(nestedDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_ImportsNestedZipWithIoStoreFiles()
    {
        var root = CreateTemporaryDirectory();
        var testGameName = "Relay Test " + Guid.NewGuid().ToString("N");
        try
        {
            var gameDirectory = Path.Combine(root, testGameName);
            Directory.CreateDirectory(gameDirectory);
            var innerPath = Path.Combine(root, "inner.zip");
            using (var inner = ZipFile.Open(innerPath, ZipArchiveMode.Create))
            {
                await using (var pak = inner.CreateEntry("InfiniteOxygen/InfiniteOxygen_P.pak").Open())
                    await pak.WriteAsync("UE_PAK"u8.ToArray());
                await using (var ucas = inner.CreateEntry("InfiniteOxygen/InfiniteOxygen_P.ucas").Open())
                    await ucas.WriteAsync(new byte[] { 1, 2, 3, 4 });
                await using (var utoc = inner.CreateEntry("InfiniteOxygen/InfiniteOxygen_P.utoc").Open())
                    await utoc.WriteAsync(new byte[] { 1, 2, 3, 4 });
            }

            var archivePath = Path.Combine(root, "Infinite Oxygen.zip");
            using (var outer = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                outer.CreateEntryFromFile(innerPath, "Infinite Oxygen-56-1.zip");
            }

            var scannedPaths = new List<string>();
            var result = await new ModLibraryService(
                relayShield: new FakeRelayShield(afterScan: scannedPaths.Add)).ImportAsync(
                Guid.NewGuid(),
                testGameName,
                gameDirectory,
                archivePath);

            Assert.Equal("IoStore Mod", result.ModType);
            Assert.Equal("ZIP", result.Format);
            Assert.Equal("NIEZAINSTALOWANY", result.Status);
            Assert.True(File.Exists(result.ArchivePath));
            Assert.Contains(scannedPaths, path =>
                Path.GetFileName(Path.TrimEndingDirectorySeparator(path))
                    .StartsWith(".relay-import-", StringComparison.OrdinalIgnoreCase));
            var workDirectory = Path.Combine(Path.GetDirectoryName(result.ArchivePath)!, "_work");
            Assert.True(Directory.Exists(workDirectory));
            Assert.Contains(Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories),
                path => Path.GetExtension(path).Equals(".ucas", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModLibrary_ImportsPaKAndTracksInstallDisableAndBackups()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var pakDirectory = Path.Combine(gameDirectory, "Content", "Paks", "~mods");
            Directory.CreateDirectory(pakDirectory);
            var archivePath = Path.Combine(root, "BetterAmmo.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("BetterAmmo_P/BetterAmmo.pak");
                await using var stream = entry.Open();
                await stream.WriteAsync("UE_PAK"u8.ToArray());
            }

            var paths = new AppDataPaths(root);
            var gameBackups = new GameBackupService(paths);
            var service = new ModLibraryService(
                paths,
                relayShield: new FakeRelayShield(),
                gameBackups: gameBackups);
            var imported = await service.ImportAsync(
                Guid.NewGuid(),
                "FixtureGame",
                gameDirectory,
                archivePath);

            Assert.Equal("ZIP", imported.Format);
            Assert.Equal("Standardowy mod UE", imported.ModType);
            Assert.Equal("NIEZAINSTALOWANY", imported.Status);
            Assert.True(File.Exists(imported.ArchivePath));

            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = imported.Status
            };
            await File.WriteAllTextAsync(Path.Combine(pakDirectory, "BetterAmmo.pak"), "existing");
            var installed = await service.InstallAsync(mod, gameDirectory);
            Assert.Equal("AKTYWNY", installed.Status);
            Assert.Single(installed.CopiedFiles);
            Assert.True(File.Exists(installed.CopiedFiles[0]));

            await File.WriteAllTextAsync(installed.CopiedFiles[0], "existing");
            var installedWithBackup = await service.InstallAsync(mod, gameDirectory);
            Assert.NotEmpty(installedWithBackup.BackupFiles);

            var secondRepeatedInstall = await service.InstallAsync(mod, gameDirectory);
            Assert.Equal("AKTYWNY", secondRepeatedInstall.Status);
            Assert.Empty(secondRepeatedInstall.BackupFiles);

            var active = mod with
            {
                Status = "AKTYWNY",
                CopiedFilesJson = System.Text.Json.JsonSerializer.Serialize(installed.CopiedFiles),
                BackupFilesJson = System.Text.Json.JsonSerializer.Serialize(installedWithBackup.BackupFiles)
            };
            var originalBackup = await gameBackups.GetVerifiedOriginalBackupAsync(
                mod.GameId,
                installed.CopiedFiles[0]);
            Assert.NotNull(originalBackup);
            Assert.Equal("existing", await File.ReadAllTextAsync(originalBackup.Path));
            var disabled = await service.DisableAsync(active);
            Assert.Equal("WYŁĄCZONY", disabled.Status);
            Assert.True(File.Exists(installed.CopiedFiles[0]));
            Assert.Equal("existing", await File.ReadAllTextAsync(installed.CopiedFiles[0]));

            var restarted = await service.InstallAsync(mod, gameDirectory);
            Assert.Equal("AKTYWNY", restarted.Status);
            Assert.Equal(installedWithBackup.BackupFiles, restarted.BackupFiles);
            Assert.Single(Directory.EnumerateFiles(
                Path.Combine(Path.GetDirectoryName(mod.ArchivePath)!, "backups")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GodotPckImportAndInstallPreservesOriginalPck()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameDirectory = Path.Combine(root, "game");
            var modsDirectory = Path.Combine(gameDirectory, "mods-unpacked");
            Directory.CreateDirectory(modsDirectory);
            var originalPck = Path.Combine(gameDirectory, "game.pck");
            await File.WriteAllBytesAsync(originalPck, "original"u8.ToArray());
            var modPck = Path.Combine(root, "addon.pck");
            await File.WriteAllBytesAsync(modPck, "addon"u8.ToArray());

            var service = new ModLibraryService(relayShield: new FakeRelayShield());
            var imported = await service.ImportAsync(
                Guid.NewGuid(), "Godot Game", gameDirectory, modPck);

            Assert.Equal("PCK", imported.Format);
            Assert.Equal("Pakiet Godot PCK", imported.ModType);
            var mod = new Mod
            {
                GameId = Guid.NewGuid(),
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType
            };
            var installed = await service.InstallAsync(mod, gameDirectory, modsDirectory);

            Assert.Equal("AKTYWNY", installed.Status);
            Assert.Single(installed.CopiedFiles);
            Assert.NotEqual(originalPck, installed.CopiedFiles[0]);
            Assert.Equal("original", await File.ReadAllTextAsync(originalPck));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DisablingManagedLoader_IsBlockedByActiveDependentMod()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var repository = new SqliteModRepository(paths);
            var service = new ModLibraryService(paths, modRepository: repository);
            var gameId = Guid.NewGuid();
            await new SqliteGameRepository(paths).UpsertAsync(new Game
            {
                Id = gameId,
                Name = "Unity fixture",
                InstallPath = root
            });
            var loader = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = gameId,
                Name = "BepInEx (Relay)",
                ModType = "Relay Managed Loader: BepInEx",
                Status = "AKTYWNY"
            };
            var dependent = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = gameId,
                Name = "BepInEx plugin",
                ModType = "BepInEx Mod",
                Status = "AKTYWNY"
            };
            await repository.UpsertAsync(loader);
            await repository.UpsertAsync(dependent);

            var result = await service.DisableAsync(loader);

            Assert.Equal("OSTRZEŻENIE", result.Status);
            Assert.Contains("BepInEx plugin", result.ErrorMessage);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BepInExDetection_ReportsVersionRuntimeArchitectureAndLoaderFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var core = Path.Combine(root, "BepInEx", "core");
            Directory.CreateDirectory(Path.Combine(root, "BepInEx", "plugins"));
            Directory.CreateDirectory(Path.Combine(root, "BepInEx", "patchers"));
            Directory.CreateDirectory(Path.Combine(root, "BepInEx", "config"));
            Directory.CreateDirectory(core);
            File.Copy(
                typeof(ModLibraryService).Assembly.Location,
                Path.Combine(core, "BepInEx.dll"));
            File.Copy(
                typeof(ModLibraryService).Assembly.Location,
                Path.Combine(core, "BepInEx.Unity.Mono.dll"));
            File.Copy(
                Environment.ProcessPath!,
                Path.Combine(root, "winhttp.dll"));
            File.WriteAllText(Path.Combine(root, "doorstop_config.ini"), "[UnityDoorstop]");

            var result = new ModLibraryService().DetectBepInEx(root, Environment.ProcessPath);

            Assert.True(result.IsInstalled);
            Assert.NotNull(result.Version);
            Assert.Equal("Mono", result.Runtime);
            Assert.True(result.Architecture is "x86" or "x64");
            Assert.True(result.HasCore);
            Assert.True(result.HasPlugins);
            Assert.True(result.HasPatchers);
            Assert.True(result.HasConfig);
            Assert.True(result.HasWinHttpProxy);
            Assert.True(result.HasDoorstopConfig);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BepInExMod_DeploysPreservedFoldersAndChecksCompatibility()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameId = Guid.NewGuid();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var core = Path.Combine(gameDirectory, "BepInEx", "core");
            var plugins = Path.Combine(gameDirectory, "BepInEx", "plugins", "Example");
            Directory.CreateDirectory(core);
            Directory.CreateDirectory(plugins);
            File.Copy(
                typeof(ModLibraryService).Assembly.Location,
                Path.Combine(core, "BepInEx.dll"));
            File.Copy(
                typeof(ModLibraryService).Assembly.Location,
                Path.Combine(core, "BepInEx.Unity.Mono.dll"));
            File.WriteAllText(Path.Combine(gameDirectory, "doorstop_config.ini"), "[UnityDoorstop]");
            var originalPlugin = Path.Combine(plugins, "Plugin.dll");
            await File.WriteAllTextAsync(originalPlugin, "original plugin");

            var archivePath = Path.Combine(root, "Example.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                await using (var stream = archive.CreateEntry(
                                 "BepInEx/plugins/Example/Plugin.dll").Open())
                    await stream.WriteAsync("replacement plugin"u8.ToArray());
                await using (var stream = archive.CreateEntry(
                                 "BepInEx/config/Example/settings.cfg").Open())
                    await stream.WriteAsync("enabled=true"u8.ToArray());
                await using (var stream = archive.CreateEntry(
                                 "BepInEx/patchers/Example/Patcher.dll").Open())
                    await stream.WriteAsync("patcher"u8.ToArray());
                await using (var stream = archive.CreateEntry("plugins/RootPlugin.dll").Open())
                    await stream.WriteAsync("root plugin"u8.ToArray());
                await using (var stream = archive.CreateEntry("manifest.json").Open())
                    await stream.WriteAsync(
                        "{\"name\":\"Example\",\"loader\":\"BepInEx\"}"u8.ToArray());
            }

            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            var shield = new FakeRelayShield();
            var service = new ModLibraryService(
                paths,
                relayShield: shield,
                gameBackups: new GameBackupService(paths));
            var imported = await service.ImportAsync(
                gameId,
                "FixtureGame",
                gameDirectory,
                archivePath);
            Assert.StartsWith("BepInEx", imported.ModType);
            Assert.Contains("Wykryto BepInEx", imported.CompatibilityMessage);
            Assert.Equal(2, shield.ScanCalls);

            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = gameId,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = imported.Status
            };
            var installed = await service.InstallAsync(mod, gameDirectory);

            Assert.Equal("AKTYWNY", installed.Status);
            Assert.Equal(4, installed.CopiedFiles.Count);
            Assert.Contains(Path.Combine(gameDirectory, "BepInEx", "plugins", "Example", "Plugin.dll"),
                installed.CopiedFiles);
            Assert.Contains(Path.Combine(gameDirectory, "BepInEx", "plugins", "RootPlugin.dll"),
                installed.CopiedFiles);
            Assert.DoesNotContain(
                Path.Combine(gameDirectory, "BepInEx", "plugins", "plugins", "RootPlugin.dll"),
                installed.CopiedFiles);
            Assert.Contains(Path.Combine(gameDirectory, "BepInEx", "config", "Example", "settings.cfg"),
                installed.CopiedFiles);
            Assert.Contains(Path.Combine(gameDirectory, "BepInEx", "patchers", "Example", "Patcher.dll"),
                installed.CopiedFiles);
            Assert.Equal("replacement plugin", await File.ReadAllTextAsync(originalPlugin));
            Assert.Single(installed.BackupFiles);
            Assert.Equal("original plugin",
                await File.ReadAllTextAsync(installed.BackupFiles.Single()));

            var checkedMod = mod with
            {
                Status = installed.Status,
                CopiedFilesJson = System.Text.Json.JsonSerializer.Serialize(installed.CopiedFiles),
                BackupFilesJson = System.Text.Json.JsonSerializer.Serialize(installed.BackupFiles),
                DeploymentFilesJson = System.Text.Json.JsonSerializer.Serialize(installed.DeploymentFiles)
            };
            var check = await service.VerifyAsync(checkedMod, gameDirectory);
            Assert.True(check.IsHealthy, check.ErrorMessage);

            var missingPath = Path.Combine(gameDirectory, "BepInEx", "config", "Example", "settings.cfg");
            File.Delete(missingPath);
            var unverified = await service.VerifyAsync(checkedMod, gameDirectory);
            Assert.False(unverified.IsHealthy);
            Assert.Contains("czystego wyniku SHIELD", unverified.ErrorMessage);
            Assert.False(File.Exists(missingPath));

            var scanner = new FakeRelayShield(actualHashes: true);
            var workDirectory = Path.Combine(Path.GetDirectoryName(checkedMod.ArchivePath)!, "_work");
            await new ModShieldResults(paths).RecordAsync(checkedMod,
                await scanner.ScanAsync(checkedMod.ArchivePath!),
                await scanner.ScanAsync(workDirectory));
            var repaired = await service.VerifyAsync(checkedMod, gameDirectory);
            Assert.True(repaired.IsHealthy, repaired.ErrorMessage);
            Assert.Contains(missingPath, repaired.RepairedPaths);
            Assert.Equal("enabled=true", await File.ReadAllTextAsync(missingPath));

            var disabled = await service.DisableAsync(checkedMod);
            Assert.Equal("WYŁĄCZONY", disabled.Status);
            Assert.Equal("original plugin", await File.ReadAllTextAsync(originalPlugin));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BepInExMod_ReportsMissingLoaderAndDoesNotDeploy()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameId = Guid.NewGuid();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            Directory.CreateDirectory(gameDirectory);
            var archivePath = Path.Combine(root, "Example.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                await using var stream = archive.CreateEntry(
                    "BepInEx/plugins/Example/Plugin.dll").Open();
                await stream.WriteAsync("plugin"u8.ToArray());
            }

            var shield = new FakeRelayShield();
            var service = new ModLibraryService(
                new AppDataPaths(Path.Combine(root, "relay-data")),
                relayShield: shield);
            var imported = await service.ImportAsync(
                gameId,
                "FixtureGame",
                gameDirectory,
                archivePath);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = gameId,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = imported.Status
            };

            Assert.Contains("Nie wykryto kompletnego BepInEx", imported.CompatibilityMessage);
            Assert.Equal(2, shield.ScanCalls);
            var result = await service.InstallAsync(mod, gameDirectory);

            Assert.Equal("BŁĄD", result.Status);
            Assert.Contains("Nie wykryto kompletnego BepInEx", result.ErrorMessage);
            Assert.False(Directory.Exists(Path.Combine(gameDirectory, "BepInEx", "plugins")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MelonLoaderMod_UsesRecognizedArchiveLayoutAndRejectsSpoofedLoaderFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameId = Guid.NewGuid();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            var melonDirectory = Path.Combine(gameDirectory, "MelonLoader");
            Directory.CreateDirectory(melonDirectory);
            File.Copy(
                typeof(ModLibraryService).Assembly.Location,
                Path.Combine(melonDirectory, "MelonLoader.dll"));
            File.Copy(
                typeof(ModLibraryService).Assembly.Location,
                Path.Combine(gameDirectory, "version.dll"));

            var archivePath = Path.Combine(root, "MelonPlugin.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                await using (var stream = archive.CreateEntry(
                                 "MelonLoader/Mods/Sample/Plugin.dll").Open())
                await using (var source = File.OpenRead(typeof(ModLibraryService).Assembly.Location))
                    await source.CopyToAsync(stream);
                await using var config = archive.CreateEntry(
                    "MelonLoader/Mods/Sample/config.json").Open();
                await config.WriteAsync("{}"u8.ToArray());
            }

            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            var shield = new FakeRelayShield();
            var service = new ModLibraryService(paths, relayShield: shield);
            var imported = await service.ImportAsync(
                gameId,
                "FixtureGame",
                gameDirectory,
                archivePath);
            var mod = new Mod
            {
                Id = imported.ModId,
                GameId = gameId,
                Name = imported.Name,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = imported.ModType,
                Status = imported.Status
            };

            Assert.StartsWith("MelonLoader", imported.ModType);
            Assert.Contains("Nie wykryto kompletnego MelonLoadera", imported.CompatibilityMessage);
            Assert.Equal(2, shield.ScanCalls);

            var result = await service.InstallAsync(mod, gameDirectory);

            Assert.Equal("BŁĄD", result.Status);
            Assert.Contains("Nie wykryto kompletnego MelonLoadera", result.ErrorMessage);
            Assert.False(File.Exists(Path.Combine(gameDirectory, "Mods", "Sample", "Plugin.dll")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UnityModRecognition_UsesManifestAndKeepsMissingCompatibilityUnknown()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var gameId = Guid.NewGuid();
            var gameDirectory = Path.Combine(root, "FixtureGame");
            Directory.CreateDirectory(gameDirectory);
            var paths = new AppDataPaths(Path.Combine(root, "relay-data"));
            var service = new ModLibraryService(
                paths,
                relayShield: new FakeRelayShield(),
                engineDetector: new FixedGameEngineDetector(new EngineDetectionResult
                {
                    EngineName = "Unity",
                    Score = 100,
                    Status = "UN",
                    UnityRuntime = "Mono"
                }));

            async Task<string> CreateArchiveAsync(
                string name,
                string manifest,
                string dllEntryName = "Plugin.dll")
            {
                var archivePath = Path.Combine(root, name + ".zip");
                using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
                await using (var stream = archive.CreateEntry(dllEntryName).Open())
                    await stream.WriteAsync("not an executable assembly"u8.ToArray());
                await using (var stream = archive.CreateEntry("manifest.json").Open())
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(manifest));
                return archivePath;
            }

            var mismatchArchive = await CreateArchiveAsync(
                "UnityMismatch",
                """{"loader":"BepInEx","game":"OtherGame","runtime":"IL2CPP","targetPath":"BepInEx/patchers"}""");
            var mismatch = await service.ImportAsync(
                gameId, "FixtureGame", gameDirectory, mismatchArchive);

            Assert.True(mismatch.UnityRecognition is not null, mismatch.ModType);
            Assert.Equal(UnityModLoader.BepInEx, mismatch.UnityRecognition.RequiredLoader);
            Assert.Equal(UnityModCompatibility.Incompatible, mismatch.UnityRecognition.GameCompatibility);
            Assert.Equal(UnityModRuntime.IL2CPP, mismatch.UnityRecognition.Runtime);
            Assert.Equal(
                Path.Combine(gameDirectory, "BepInEx", "patchers"),
                Assert.Single(mismatch.UnityRecognition.TargetInstallPaths));
            Assert.Contains("OtherGame", mismatch.CompatibilityMessage);

            var runtimeMismatchArchive = await CreateArchiveAsync(
                "UnityRuntimeMismatch",
                """{"loader":"BepInEx","game":"FixtureGame","runtime":"IL2CPP"}""");
            var runtimeMismatch = await service.ImportAsync(
                gameId, "FixtureGame", gameDirectory, runtimeMismatchArchive);

            Assert.NotNull(runtimeMismatch.UnityRecognition);
            Assert.Equal(UnityModCompatibility.Incompatible, runtimeMismatch.UnityRecognition.GameCompatibility);
            Assert.Equal(UnityModRuntime.IL2CPP, runtimeMismatch.UnityRecognition.Runtime);
            Assert.Equal(UnityModRuntime.Mono, runtimeMismatch.UnityRecognition.GameRuntime);
            Assert.Contains("IL2CPP", runtimeMismatch.CompatibilityMessage);

            var melonLoaderArchive = await CreateArchiveAsync(
                "UnityMelonLoader",
                """{"dependencies":["LavaGang-MelonLoader"],"game":"FixtureGame","runtime":"Mono","targetPath":"UserLibs"}""");
            var melonLoader = await service.ImportAsync(
                gameId, "FixtureGame", gameDirectory, melonLoaderArchive);

            Assert.NotNull(melonLoader.UnityRecognition);
            Assert.Equal(UnityModLoader.MelonLoader, melonLoader.UnityRecognition.RequiredLoader);
            Assert.Equal(UnityModCompatibility.Compatible, melonLoader.UnityRecognition.GameCompatibility);
            Assert.Equal(UnityModRuntime.Mono, melonLoader.UnityRecognition.Runtime);
            Assert.Equal(
                Path.Combine(gameDirectory, "UserLibs"),
                Assert.Single(melonLoader.UnityRecognition.TargetInstallPaths));

            var conflictArchive = await CreateArchiveAsync(
                "UnityLoaderConflict",
                """{"loader":"MelonLoader"}""",
                "BepInEx/plugins/Plugin.dll");
            var conflict = await service.ImportAsync(
                gameId, "FixtureGame", gameDirectory, conflictArchive);

            Assert.NotNull(conflict.UnityRecognition);
            Assert.Equal(UnityModLoader.Unknown, conflict.UnityRecognition.RequiredLoader);
            Assert.Contains("różne Mod Loadery", conflict.CompatibilityMessage);

            var unknownArchive = await CreateArchiveAsync(
                "UnityUnknown",
                """{"loader":"BepInEx"}""");
            var unknown = await service.ImportAsync(
                gameId, "FixtureGame", gameDirectory, unknownArchive);

            Assert.NotNull(unknown.UnityRecognition);
            Assert.Equal(UnityModLoader.BepInEx, unknown.UnityRecognition.RequiredLoader);
            Assert.Equal(UnityModCompatibility.Unknown, unknown.UnityRecognition.GameCompatibility);
            Assert.Equal(UnityModRuntime.Unknown, unknown.UnityRecognition.Runtime);
            Assert.Equal(
                Path.Combine(gameDirectory, "BepInEx", "plugins"),
                Assert.Single(unknown.UnityRecognition.TargetInstallPaths));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GodotZipManifestRecognizesModLoader()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var zipPath = Path.Combine(root, "loader-mod.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("sample/manifest.json");
                await using var writer = entry.Open();
                await writer.WriteAsync("{"u8.ToArray());
                await writer.WriteAsync(" \"name\":\"Sample\", \"godot_mod_loader\":true "u8.ToArray());
                await writer.WriteAsync("}"u8.ToArray());
            }

            var imported = await new ModLibraryService(relayShield: new FakeRelayShield()).ImportAsync(
                Guid.NewGuid(), "Godot Game", root, zipPath);

            Assert.Equal("Godot Mod Loader", imported.ModType);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GodotIntegratedLoaderInsidePckIsDetectedAsBuiltIn()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var pckPath = Path.Combine(root, "Brotato.pck");
            await File.WriteAllBytesAsync(pckPath,
                Encoding.ASCII.GetBytes("GDPC\0mod_loader.mods-unpacked"));

            var status = new ModLibraryService().DetectGodotModLoader(root);

            Assert.Equal(GodotModLoaderStatus.Wbudowany, status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GodotModLoaderInstallWarnsWhenLoaderIsMissing()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var mod = new Mod
            {
                GameId = Guid.NewGuid(),
                Name = "Test Mod",
                ArchivePath = Path.Combine(root, "missing.zip"),
                ArchiveSize = 0,
                Format = "ZIP",
                ModType = "Godot Mod Loader"
            };
            await File.WriteAllTextAsync(mod.ArchivePath!, "test");

            var result = await new ModLibraryService().InstallAsync(mod, root);

            Assert.Equal("BŁĄD", result.Status);
            Assert.Contains("Mod Loadera", result.ErrorMessage);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_EicarThreatBlocksImport()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "eicar.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                await using var stream = archive.CreateEntry("eicar.txt").Open();
                await stream.WriteAsync("EICAR-STANDARD-ANTIVIRUS-TEST-FILE"u8.ToArray());
            }

            var shield = new FakeRelayShield("THREAT_FOUND", detectedThreat: "EICAR-Test-File");
            var service = new ModLibraryService(
                new AppDataPaths(root),
                new ModWarehouseService(new AppDataPaths(root)),
                shield);

            var gameId = Guid.NewGuid();
            var threat = await Assert.ThrowsAsync<RelayShieldThreatException>(() =>
                service.ImportAsync(gameId, "FixtureGame", root, archivePath));
            Assert.Equal(gameId, threat.Scan.GameId);
            Assert.NotNull(threat.Scan.ModId);

            Assert.True(File.Exists(archivePath));
            Assert.False(Directory.Exists(Path.Combine(root, "Relay", "Mods")));
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                Assert.Equal(archivePath, file);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_RealArchiveScanReturnsRecordedResult()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var service = new RelayShieldService(paths);
            var status = await service.GetStatusAsync();
            if (!status.IsAvailable)
                return;

            var target = Path.Combine(root, "relay-eicar-test.zip");
            using (var archive = ZipFile.Open(target, ZipArchiveMode.Create))
            {
                await using var entry = archive.CreateEntry("eicar.txt").Open();
                await entry.WriteAsync(
                    "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*"u8.ToArray());
            }

            var result = await service.ScanAsync(target);

            Assert.True(
                result.Status is "THREAT_FOUND" or "QUARANTINE",
                $"Relay Shield did not block the EICAR test sample: {result.Status}; output={result.Output}");
            Assert.Contains(result.DetectedThreats,
                name => name.Contains("EICAR", StringComparison.OrdinalIgnoreCase));
            Assert.True(result.Sha256.Length is 0 or 64);
            Assert.Contains(await service.GetHistoryAsync(), item => item.Id == result.Id);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_UnavailableDefenderBlocksImport()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "ordinary.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                archive.CreateEntry("ordinary.txt");
            }

            var shield = new FakeRelayShield("CLEAN", isAvailable: false);
            var service = new ModLibraryService(
                new AppDataPaths(root),
                new ModWarehouseService(new AppDataPaths(root)),
                shield);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ImportAsync(Guid.NewGuid(), "FixtureGame", root, archivePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_InterruptedScanBlocksImport()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "ordinary.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                archive.CreateEntry("ordinary.txt");
            }

            var shield = new FakeRelayShield("INTERRUPTED");
            var service = new ModLibraryService(
                new AppDataPaths(root),
                new ModWarehouseService(new AppDataPaths(root)),
                shield);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ImportAsync(Guid.NewGuid(), "FixtureGame", root, archivePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FailOnSecondGameBackupService(IGameBackupService inner) : IGameBackupService
    {
        private int _backupCalls;

        public Task EnsureGameFolderAsync(
            Game game,
            CancellationToken cancellationToken = default) =>
            inner.EnsureGameFolderAsync(game, cancellationToken);

        public Task<string> BackupOriginalFileAsync(
            Game game,
            string originalPath,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _backupCalls) == 2)
                return Task.FromException<string>(new IOException("Simulated backup failure."));

            return inner.BackupOriginalFileAsync(game, originalPath, cancellationToken);
        }

        public Task<GameBackupFile?> GetVerifiedOriginalBackupAsync(
            Guid gameId,
            string originalPath,
            CancellationToken cancellationToken = default) =>
            inner.GetVerifiedOriginalBackupAsync(gameId, originalPath, cancellationToken);

        public Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyAsync(
            Game game,
            IReadOnlyCollection<string> requiredOriginalPaths,
            CancellationToken cancellationToken = default) =>
            inner.VerifyAsync(game, requiredOriginalPaths, cancellationToken);
    }

    private sealed class ConfigurationTestModLibraryService(
        Guid? failedInstallModId = null,
        bool? rollbackCompleted = true)
        : IModLibraryService
    {
        public bool ThrowOnInstall { get; set; }
        public List<(Guid ModId, string Status)> Transitions { get; } = [];

        public Task<ModVerificationResult> VerifyAsync(
            Mod mod,
            string installPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModVerificationResult
            {
                IsHealthy = true,
                ErrorMessage = null,
                RepairedPaths = []
            });

        public Task<ModIdentity> AnalyzeIdentityAsync(
            Game game,
            Mod mod,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModIdentity>(new NotSupportedException());

        public bool IsIdentityCurrent(Mod mod) => true;

        public Task<ModDeploymentVerificationResult> VerifyDeploymentStateAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDeploymentVerificationResult
            {
                Issues = [],
                RequiredBackupPaths = []
            });

        public Task<ModDeploymentRecoveryResult> RecoverOrphanedDeploymentAsync(
            Game game,
            Guid orphanModId,
            string destinationPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDeploymentRecoveryResult
            {
                Completed = false,
                Description = "Not supported in this test."
            });

        public Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverInterruptedInstallsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModInstallRecoveryResult>>([]);

        public Task<ModImportResult> ImportAsync(
            Guid gameId,
            string gameName,
            string installPath,
            string archivePath,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModImportResult>(new NotSupportedException());

        public Task<ModImportResult> ImportLoaderPackageAsync(
            Guid gameId,
            string gameName,
            string installPath,
            string archivePath,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModImportResult>(new NotSupportedException());

        public Task<ModImportResult> PrepareUpdateArchiveAsync(
            Game game,
            Mod existingMod,
            string archivePath,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModImportResult>(new NotSupportedException());

        public string FindPakDirectory(string installPath) => string.Empty;
        public string FindGodotModDirectory(string installPath) => string.Empty;
        public string FindUnityModDirectory(string installPath) => string.Empty;
        public GodotModLoaderStatus DetectGodotModLoader(string installPath) =>
            GodotModLoaderStatus.BrakPotwierdzenia;
        public BepInExInstallation DetectBepInEx(string installPath, string? executablePath = null) =>
            new();

        public Task<ModImportResult> InstallAsync(
            Mod mod,
            string installPath,
            string? targetDirectory = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ThrowOnInstall)
                throw new IOException("Symulowane przerwanie przywracania.");
            if (mod.Id == failedInstallModId)
            {
                Transitions.Add((mod.Id, "BŁĄD"));
                return Task.FromResult(CreateResult(mod, "BŁĄD") with
                {
                    ErrorMessage = "Symulowany błąd instalacji.",
                    RollbackCompleted = rollbackCompleted
                });
            }

            Transitions.Add((mod.Id, "AKTYWNY"));
            return Task.FromResult(CreateResult(mod, "AKTYWNY"));
        }

        public Task<ModImportResult> InstallManagedLoaderAsync(
            Mod mod,
            string installPath,
            IReadOnlyCollection<string> confirmedExistingFiles,
            CancellationToken cancellationToken = default) =>
            InstallAsync(mod, installPath, null, cancellationToken);

        public Task<ModImportResult> DisableAsync(
            Mod mod,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Transitions.Add((mod.Id, "WYŁĄCZONY"));
            return Task.FromResult(CreateResult(mod, "WYŁĄCZONY"));
        }

        public Task<ModImportResult> WithdrawForSafeScanAsync(
            Mod mod,
            CancellationToken cancellationToken = default) =>
            DisableAsync(mod, cancellationToken);

        private static ModImportResult CreateResult(Mod mod, string status) => new()
        {
            Name = mod.Name,
            ArchivePath = mod.ArchivePath ?? string.Empty,
            ArchiveSize = mod.ArchiveSize,
            Format = mod.Format,
            ModType = mod.ModType,
            Status = status,
            CopiedFiles = [],
            BackupFiles = []
        };
    }

    private sealed class FakeRelayShield(
        string scanStatus = "CLEAN",
        string? detectedThreat = null,
        bool isAvailable = true,
        bool actualHashes = true,
        string? workStatus = null,
        Action<string>? afterScan = null) : IRelayShieldService
    {
        public event EventHandler<RelayShieldProgress>? ProgressChanged;
        public int ScanCalls { get; private set; }
        public void ReportProgress(int percent, string phase, string description)
        {
            ProgressChanged?.Invoke(
                this,
                new RelayShieldProgress(percent, phase, description));
        }
        public Task<RelayShieldStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new RelayShieldStatus
            {
                IsAvailable = isAvailable,
                IsEnabled = isAvailable,
                MpCmdRunPath = isAvailable ? @"C:\ProgramData\RelayTest\MpCmdRun.exe" : string.Empty,
                AntivirusSignatureVersion = "1.2.3-test",
                ErrorMessage = isAvailable ? null : "Defender unavailable"
            });
        }

        public Task<RelayShieldScanResult> ScanAsync(
            string path,
            CancellationToken cancellationToken = default,
            Guid? gameId = null,
            Guid? modId = null)
        {
            ScanCalls++;
            var status = Directory.Exists(path) && workStatus is not null ? workStatus : scanStatus;
            var threats = string.IsNullOrWhiteSpace(detectedThreat)
                ? Array.Empty<string>()
                : new[] { detectedThreat };
            var result = new RelayShieldScanResult
            {
                GameId = gameId,
                ModId = modId,
                TargetPath = Path.GetFullPath(path),
                TargetName = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)),
                Status = status,
                ExitCode = status is "CLEAN" or "INTERRUPTED" ? 0 : 2,
                Output = status,
                Sha256 = actualHashes ? HashTestTarget(path) : new string('A', 64),
                Size = 1,
                AntivirusSignatureVersion = "1.2.3-test",
                DetectedThreats = threats,
                WasQuarantined = status == "QUARANTINE",
                ScannedAt = DateTimeOffset.UtcNow
            };
            afterScan?.Invoke(path);
            return Task.FromResult(result);
        }

        private static string HashTestTarget(string path)
        {
            if (File.Exists(path))
                return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                         .OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
            {
                var name = Encoding.UTF8.GetBytes(Path.GetRelativePath(path, file).Replace('\\', '/'));
                var length = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(length, name.Length);
                hash.AppendData(length);
                hash.AppendData(name);
                hash.AppendData(SHA256.HashData(File.ReadAllBytes(file)));
            }
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }

        public Task<IReadOnlyList<RelayShieldScanResult>> GetHistoryAsync(
            int limit = 100,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<RelayShieldScanResult>>([]);
        }
    }

    private sealed class FixedGameEngineDetector(EngineDetectionResult result) : IGameEngineDetector
    {
        public Task<EngineDetectionResult> DetectAsync(
            string installPath,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }
    }

    private sealed class UnexpectedRequestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(
                new InvalidOperationException("The test must reject the mod before making a request."));
    }

    private sealed class FakeRunningGameDetector(
        bool isRunning,
        Exception? error = null) : IRunningGameDetector
    {
        public Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (error is not null)
                return Task.FromException<bool>(error);
            return Task.FromResult(isRunning);
        }

        public FakeRunningGameDetector(Exception error) : this(false, error) { }
    }

    private static async Task WriteValidPeExecutableAsync(string path, byte[] payload)
    {
        var bytes = new byte[Math.Max(128 * 1024, 64 + payload.Length + 4096)];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        Binary.WriteUInt32(bytes, 60, 64);
        Encoding.ASCII.GetBytes("PE\0\0").CopyTo(bytes, 64);
        Binary.WriteUInt16(bytes, 68, 0x8664);
        Binary.WriteUInt16(bytes, 70, 1);
        payload.CopyTo(bytes, 4096);
        await File.WriteAllBytesAsync(path, bytes);
    }

    private static class Binary
    {
        public static void WriteUInt16(byte[] bytes, int offset, ushort value)
        {
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
        }

        public static void WriteUInt32(byte[] bytes, int offset, uint value)
        {
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
            bytes[offset + 2] = (byte)(value >> 16);
            bytes[offset + 3] = (byte)(value >> 24);
        }
    }

    private sealed class CatalogHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var content = request.RequestUri?.AbsolutePath.Contains("appdetails", StringComparison.Ordinal) == true
                ? """{"2073850":{"success":true,"data":{"release_date":{"coming_soon":false,"date":"7 Dec, 2023"}}}}"""
                : """{"items":[{"id":2073850,"name":"THE FINALS","tiny_image":"https://cdn.example.com/finals.jpg"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content)
            });
        }
    }

    private sealed class ArtworkHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public bool HeroMissing { get; init; }
        public bool InvalidHero { get; init; }
        public string ScreenshotUrl { get; init; } = "https://shared.fastly.steamstatic.com/screenshots/example.jpg";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            if (path.EndsWith("library_hero.jpg", StringComparison.Ordinal) && HeroMissing)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path.EndsWith("library_hero.jpg", StringComparison.Ordinal) && InvalidHero)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x00, 0x01])
                });
            if (path.EndsWith("appdetails", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"1962700\":{\"success\":true,\"data\":{\"screenshots\":[{\"path_full\":\"" +
                                                ScreenshotUrl + "\"}]}}}")
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0xff, 0xd8, 0xff, 0xd9])
            });
        }
    }

    private sealed class BannerHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? RequestPath { get; private set; }
        public bool InvalidImage { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestPath = request.RequestUri?.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(InvalidImage ? [0x00, 0x01] : [0xFF, 0xD8, 0xFF, 0xD9])
            });
        }
    }

    private static async Task InsertInterruptedInstallAsync(
        AppDataPaths paths,
        Guid transactionId,
        Game game,
        Mod mod,
        string sourcePath,
        string destinationPath,
        string? originalBackupPath,
        string deployedContent,
        string originalContent,
        bool originalExisted = true,
        IReadOnlyList<string>? createdDirectories = null)
    {
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deployedContent)))
            .ToLowerInvariant();
        var backupBytes = Encoding.UTF8.GetBytes(originalContent);
        var backupHash = Convert.ToHexString(SHA256.HashData(backupBytes)).ToLowerInvariant();
        var fileId = Guid.NewGuid();
        var stagingPath = Path.Combine(
            Path.GetDirectoryName(destinationPath)!,
            $".relay-install-{transactionId:N}-{fileId:N}.tmp");
        var now = DateTimeOffset.UtcNow.ToString("O");
        if (originalExisted)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(originalBackupPath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalBackupPath)!);
            await File.WriteAllBytesAsync(originalBackupPath, backupBytes);
        }

        await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
        await connection.OpenAsync();
        await using (var transactionCommand = connection.CreateCommand())
        {
            transactionCommand.CommandText = """
                INSERT INTO InstallTransactions
                    (TransactionId, GameId, GameName, ModId, ModName, InstallPath,
                     PreviousRegistryJson, State, StartedAt, UpdatedAt)
                VALUES
                    ($transactionId, $gameId, $gameName, $modId, $modName, $installPath,
                     '[]', 'INSTALLING', $now, $now);
                """;
            transactionCommand.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
            transactionCommand.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
            transactionCommand.Parameters.AddWithValue("$gameName", game.Name);
            transactionCommand.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
            transactionCommand.Parameters.AddWithValue("$modName", mod.Name);
            transactionCommand.Parameters.AddWithValue("$installPath", Path.GetFullPath(game.InstallPath));
            transactionCommand.Parameters.AddWithValue("$now", now);
            await transactionCommand.ExecuteNonQueryAsync();
        }

        await using var fileCommand = connection.CreateCommand();
        fileCommand.CommandText = """
            INSERT INTO InstallTransactionFiles
                (Id, TransactionId, Sequence, SourcePath, DestinationPath, SourceSha256,
                 OriginalExisted, OriginalBackupPath, OriginalBackupSha256, OriginalBackupSize,
                 StagingPath, CreatedDirectoriesJson, State, Method)
            VALUES
                ($id, $transactionId, 0, $sourcePath, $destinationPath, $sourceHash,
                 $originalExisted, $backupPath, $backupHash, $backupSize, $stagingPath,
                 $createdDirectories, 'DEPLOYED', 'COPY');
            """;
        fileCommand.Parameters.AddWithValue("$id", fileId.ToString("D"));
        fileCommand.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
        fileCommand.Parameters.AddWithValue("$sourcePath", Path.GetFullPath(sourcePath));
        fileCommand.Parameters.AddWithValue("$destinationPath", Path.GetFullPath(destinationPath));
        fileCommand.Parameters.AddWithValue("$sourceHash", sourceHash);
        fileCommand.Parameters.AddWithValue("$originalExisted", originalExisted ? 1 : 0);
        fileCommand.Parameters.AddWithValue(
            "$backupPath",
            originalBackupPath is null ? DBNull.Value : Path.GetFullPath(originalBackupPath));
        fileCommand.Parameters.AddWithValue("$backupHash", backupHash);
        fileCommand.Parameters.AddWithValue("$backupSize", originalExisted ? backupBytes.LongLength : 0);
        fileCommand.Parameters.AddWithValue("$stagingPath", stagingPath);
        fileCommand.Parameters.AddWithValue(
            "$createdDirectories",
            JsonSerializer.Serialize(createdDirectories ?? []));
        await fileCommand.ExecuteNonQueryAsync();
    }

    private static async Task<(
        ModLibraryService Service,
        Game Game,
        Guid ModId,
        string Destination,
        AppDataPaths Paths,
        string BackupPath)> CreateOrphanedDeploymentFixtureAsync(string root)
    {
        var paths = new AppDataPaths(Path.Combine(root, "data"));
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        var gameDirectory = Path.Combine(root, "FixtureGame");
        var destination = Path.Combine(
            gameDirectory,
            "Content",
            "Paks",
            "~mods",
            "RELAY_SHIELD_Test04.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var game = new Game { Name = "Fixture Game", InstallPath = gameDirectory };
        var games = new SqliteGameRepository(paths);
        await games.UpsertAsync(game);
        await File.WriteAllTextAsync(destination, "original game file");
        var backups = new GameBackupService(paths);
        var backupPath = await backups.BackupOriginalFileAsync(game, destination);
        const string deployedContent = "deployed mod archive";
        await File.WriteAllTextAsync(destination, deployedContent);
        var modId = Guid.NewGuid();

        await using (var connection = new SqliteConnection(
                         $"Data Source={paths.DatabasePath};Mode=ReadWriteCreate"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO DeploymentRegistry
                    (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
                VALUES
                    ($gameId, $modId, $fileName, $sourcePath, $destinationPath, 'COPY', $sha256, $size, $deployedAt);
                """;
            command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
            command.Parameters.AddWithValue("$modId", modId.ToString("D"));
            command.Parameters.AddWithValue("$fileName", Path.GetFileName(destination));
            command.Parameters.AddWithValue("$sourcePath", Path.Combine(root, "missing-mod-source"));
            command.Parameters.AddWithValue("$destinationPath", destination);
            command.Parameters.AddWithValue(
                "$sha256",
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deployedContent))).ToLowerInvariant());
            command.Parameters.AddWithValue("$size", Encoding.UTF8.GetByteCount(deployedContent));
            command.Parameters.AddWithValue("$deployedAt", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        var service = new ModLibraryService(
            paths,
            gameBackups: backups,
            gameRepository: games,
            gameOperations: new GameOperationState(),
            runningGameDetector: new FakeRunningGameDetector(isRunning: false),
            modRepository: new SqliteModRepository(paths));
        return (service, game, modId, destination, paths, backupPath);
    }

    private static async Task<int> CountDeploymentRowsAsync(string databasePath, Guid modId)
    {
        await using var connection = new SqliteConnection(
            $"Data Source={databasePath};Mode=ReadWriteCreate");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM DeploymentRegistry WHERE ModId = $modId;";
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(TestEnvironment.RootDirectory, $"Case.{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
