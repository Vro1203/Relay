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

namespace Relay.Tests.Infrastructure;

public sealed class InfrastructureTests
{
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
            var safeScan = new SafeScanService(paths, repository, library, shield, results);

            var threatened = await safeScan.ScanAsync(game, [mod]);
            Assert.Equal(1, threatened.Threats);
            var threatSummary = await results.GetSummaryAsync(game.Id, [mod]);
            Assert.Equal(0, threatSummary.Percent);
            Assert.Equal(1, threatSummary.Threats);

            var cleanShield = new FakeRelayShield(actualHashes: true);
            var cleanScan = new SafeScanService(paths, repository, library, cleanShield, results);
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
            var result = await new SafeScanService(paths, repository, library, shield, results)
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
            var safeScan = new SafeScanService(paths, repository, library, shield, results);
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
            await File.WriteAllTextAsync(
                archivePath,
                "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*");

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
            var safeScan = new SafeScanService(paths, repository, library, shield);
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
            Assert.True(await detectedTask);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RelayShield_DownloadTest04ArchiveIsThreat()
    {
        var target = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "RELAY_SHIELD_Test_04.zip");
        if (!File.Exists(target))
            return;

        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var result = await new RelayShieldService(paths).ScanAsync(target);

            Assert.Equal("THREAT_FOUND", result.Status);
            Assert.Contains("EICAR-Test-File", result.DetectedThreats);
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
            var expected = new AppSettings { Theme = "Dark", Language = "en-US" };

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

            var service = new ModLibraryService(relayShield: new FakeRelayShield());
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
    public void DefaultAppDataPaths_UseRelayTestsTempRoot()
    {
        var paths = new AppDataPaths();

        Assert.Equal(TestEnvironment.RootDirectory, paths.RootDirectory);
        Assert.StartsWith(TestEnvironment.RootDirectory, paths.ModsDirectory);
        Assert.False(paths.RootDirectory.StartsWith(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            StringComparison.OrdinalIgnoreCase));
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
            Assert.Equal(64, result.Sha256.Length);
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

            var result = await new ModLibraryService().DisableAsync(mod);

            Assert.Equal("WYŁĄCZONY", result.Status);
            Assert.True(File.Exists(backup));
        }
        finally
        {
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
            Assert.Single(Directory.EnumerateDirectories(paths.ModsDirectory));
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

            var result = await new ModLibraryService(relayShield: new FakeRelayShield()).ImportAsync(
                Guid.NewGuid(),
                testGameName,
                gameDirectory,
                archivePath);

            Assert.Equal("IoStore Mod", result.ModType);
            Assert.Equal("ZIP", result.Format);
            Assert.Equal("NIEZAINSTALOWANY", result.Status);
            Assert.True(File.Exists(result.ArchivePath));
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

            var service = new ModLibraryService(relayShield: new FakeRelayShield());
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
            var disabled = await service.DisableAsync(active);
            Assert.Equal("WYŁĄCZONY", disabled.Status);
            Assert.True(File.Exists(installed.CopiedFiles[0]));
            Assert.Equal("existing", await File.ReadAllTextAsync(installed.CopiedFiles[0]));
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
                result.Status is "CLEAN" or "INCONCLUSIVE" or "THREAT_FOUND"
                or "QUARANTINE" or "ERROR" or "INTERRUPTED",
                $"Unexpected Defender result: {result.Status}; output={result.Output}");
            Assert.Equal(64, result.Sha256.Length);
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

    private sealed class FakeRelayShield(
        string scanStatus = "CLEAN",
        string? detectedThreat = null,
        bool isAvailable = true,
        bool actualHashes = false,
        string? workStatus = null,
        Action<string>? afterScan = null) : IRelayShieldService
    {
        public event EventHandler<RelayShieldProgress>? ProgressChanged;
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

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(TestEnvironment.RootDirectory, $"Case.{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
