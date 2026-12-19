using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModConflictUnityTests
{
    [Fact]
    public async Task ConflictIndexBoundedReadAcceptsLimitAndStopsAtOverflow()
    {
        await using var exact = new MemoryStream([1, 2, 3, 4]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 },
            await SqliteModConflictStore.ReadBoundedBytesAsync(exact, 4, CancellationToken.None));

        await using var oversized = new MemoryStream([1, 2, 3, 4, 5, 6, 7]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SqliteModConflictStore.ReadBoundedBytesAsync(oversized, 4, CancellationToken.None));
        Assert.Equal(5, oversized.Position);
    }

    [Fact]
    public async Task UnityOversizedStandaloneAssetRemainsUnknown()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Large asset", InstallPath = Path.Combine(root, "game") };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var asset = Path.Combine(root, "large.assetbundle");
            await using (var stream = File.Create(asset))
                stream.SetLength(32L * 1024 * 1024 + 1);
            var mod = CreateUnityMod(game.Id, "Large asset", "AKTYWNY") with { ArchivePath = asset };
            var otherDirectory = Path.Combine(root, "other");
            Directory.CreateDirectory(otherDirectory);
            var otherAsset = Path.Combine(otherDirectory, "large.assetbundle");
            await File.WriteAllTextAsync(otherAsset, "verified asset");
            var other = CreateUnityMod(game.Id, "Other asset", "WYŁĄCZONY") with { ArchivePath = otherAsset };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            await repository.UpsertAsync(other);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.Contains(snapshot.Edges, edge =>
                edge.Source == "UnityAssetIndex"
                && edge.State == ModConflictState.Unknown
                && edge.Scope == ModConflictScope.Mixed
                && edge.ModIds.Contains(mod.Id)
                && edge.ModIds.Contains(other.Id));
            var check = new ModConflictCheckService(
                paths, repository, new ModLibraryService(paths), new ModConflictService(paths));
            var result = await check.CheckAsync(game, [mod, other]);
            Assert.Equal(ModConflictCheckStatus.Potential, result.Status);
            Assert.Contains(result.Findings, finding =>
                finding.Source == "UnityAssetIndex"
                && finding.State == ModConflictState.Unknown
                && !finding.IsActiveConflict);

            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT AnalysisStatus FROM ModUnityAssetIndex WHERE GameId = $game AND ModId = $mod;
                """;
            command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
            command.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
            Assert.Equal("Unknown", await command.ExecuteScalarAsync());
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task UnityEmptyArchiveDllRemainsUnknown()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Empty DLL", InstallPath = Path.Combine(root, "game") };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archivePath = Path.Combine(root, "empty.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                archive.CreateEntry("plugins/empty.dll");
            var mod = CreateUnityMod(game.Id, "Empty DLL", "AKTYWNY") with { ArchivePath = archivePath };
            await new SqliteModRepository(paths).UpsertAsync(mod);

            await new ModConflictService(paths).RefreshAsync(game.Id);

            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT AnalysisStatus FROM ModUnityAssemblyIndex WHERE GameId = $game AND ModId = $mod;
                """;
            command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
            command.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
            Assert.Equal("Unknown", await command.ExecuteScalarAsync());
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task UnityAssetsAndConfigProduceConservativeConflicts()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Unity fixture",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "UN"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);

            var first = CreateUnityMod(game.Id, "Unity A", "AKTYWNY");
            var second = CreateUnityMod(game.Id, "Unity B", "AKTYWNY");
            first = first with
            {
                ArchivePath = CreateUnityZip(
                    root,
                    first.Id,
                    "Shared.assetbundle",
                    "asset-one",
                    "[Section]\nValue=1\n")
            };
            second = second with
            {
                ArchivePath = CreateUnityZip(
                    root,
                    second.Id,
                    "Shared.assetbundle",
                    "asset-two",
                    "[Section]\nValue=2\n")
            };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.Contains(snapshot.Edges, edge =>
                edge.State == ModConflictState.FileConflict
                && edge.Source == "UnityAssetIndex"
                && edge.ModIds.Contains(first.Id)
                && edge.ModIds.Contains(second.Id));
            Assert.Contains(snapshot.Edges, edge =>
                edge.State == ModConflictState.PotentialConflict
                && edge.Source == "UnityConfigIndex"
                && edge.ModIds.Contains(first.Id)
                && edge.ModIds.Contains(second.Id));

            second = second with
            {
                ArchivePath = CreateUnityZip(
                    root,
                    second.Id,
                    "Other/Shared.assetbundle",
                    "asset-two",
                    "[Section]\nValue=2\n")
            };
            await repository.UpsertAsync(second);
            snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.DoesNotContain(snapshot.Edges, edge =>
                edge.Source == "UnityAssetIndex"
                && edge.ProblemPaths.Any(path =>
                    path.Contains("Shared.assetbundle", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task UnityBrokenDllRemainsUnknownAndDisabledPotentialIsSeparated()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Unity broken DLL",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "UN"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);

            var active = CreateUnityMod(game.Id, "Broken active", "AKTYWNY");
            var disabled = CreateUnityMod(game.Id, "Broken disabled", "WYŁĄCZONY");
            active = active with { ArchivePath = CreateBrokenDllZip(root, active.Id, "broken.dll") };
            disabled = disabled with { ArchivePath = CreateBrokenDllZip(root, disabled.Id, "broken.dll") };
            await repository.UpsertAsync(active);
            await repository.UpsertAsync(disabled);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.Contains(snapshot.Edges, edge =>
                edge.ModIds.Contains(active.Id)
                && edge.ModIds.Contains(disabled.Id)
                && edge.State == ModConflictState.Unknown
                && edge.Source == "UnityDllMetadata");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task UnityConflictCheck_DoesNotTreatDisabledOwnerAsActiveConflict()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Unity mixed activity",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "UN"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var active = CreateUnityMod(game.Id, "Active mod", "AKTYWNY") with
            {
                ArchivePath = CreateUnityAssetZip(root, "active", "Shared.assetbundle", "active")
            };
            var disabled = CreateUnityMod(game.Id, "Disabled mod", "WYŁĄCZONY") with
            {
                ArchivePath = CreateUnityAssetZip(root, "disabled", "Shared.assetbundle", "disabled")
            };
            await repository.UpsertAsync(active);
            await repository.UpsertAsync(disabled);

            var conflictService = new ModConflictService(paths);
            var checkService = new ModConflictCheckService(
                paths,
                repository,
                new ModLibraryService(paths),
                conflictService);
            var record = await checkService.CheckAsync(
                game,
                await repository.GetByGameAsync(game.Id));

            Assert.Contains(record.Findings, finding =>
                finding.State == ModConflictState.PotentialConflict
                && finding.ModIds.Contains(active.Id)
                && finding.ModIds.Contains(disabled.Id)
                && !finding.IsActiveConflict);
            Assert.DoesNotContain(record.Findings, finding => finding.IsActiveConflict);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task UnityConflictIndex_ExcludesPackageMetadataAndBepInExCoreAssemblies()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Unity package metadata",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "UN"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateUnityMod(game.Id, "Package A", "AKTYWNY") with
            {
                ArchivePath = CreatePackageMetadataZip(root, "package-a", "Package A", [1])
            };
            var second = CreateUnityMod(game.Id, "Package B", "AKTYWNY") with
            {
                ArchivePath = CreatePackageMetadataZip(root, "package-b", "Package B", [2])
            };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.DoesNotContain(snapshot.Edges, edge =>
                edge.Source is "FileIndex"
                    or "UnityAssetIndex"
                    or "UnityConfigIndex"
                    or "UnityDllMetadata");

            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = paths.DatabasePath,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*)
                FROM ModUnityAssemblyIndex
                WHERE GameId = $gameId AND SourcePath LIKE '%/BepInEx/core/%';
                """;
            command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static Mod CreateUnityMod(Guid gameId, string name, string status)
    {
        var id = Guid.NewGuid();
        return new Mod
        {
            Id = id,
            GameId = gameId,
            Name = name,
            Status = status,
            ModType = "BepInEx Mod",
            Identity = new ModIdentity
            {
                RelayModId = id,
                GameId = gameId,
                Name = name,
                Engine = "Unity",
                Runtime = "Mono",
                RequiredModLoader = "BepInEx",
                ContentSha256 = new string('e', 64),
                ArchiveSha256 = new string('f', 64),
                WorkContentSignature = "work",
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow
            }
        };
    }

    private static string CreateUnityZip(
        string root,
        Guid modId,
        string assetPath,
        string assetContent,
        string configContent)
    {
        var path = Path.Combine(root, $"{modId:N}.zip");
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(archive, assetPath, assetContent);
        WriteEntry(archive, "Config/config.cfg", configContent);
        return path;
    }

    private static string CreateBrokenDllZip(string root, Guid modId, string dllName)
    {
        var path = Path.Combine(root, $"{modId:N}.zip");
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("BepInEx/plugins/" + dllName);
        using var writer = new BinaryWriter(entry.Open());
        writer.Write(new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04 });
        return path;
    }

    private static string CreateUnityAssetZip(
        string root,
        string name,
        string assetPath,
        string content)
    {
        var path = Path.Combine(root, name + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(archive, assetPath, content);
        return path;
    }

    private static string CreatePackageMetadataZip(
        string root,
        string name,
        string packageName,
        byte[] icon)
    {
        var path = Path.Combine(root, name + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(archive, "manifest.json", $"{{\"name\":\"{packageName}\",\"version_number\":\"1.0.0\"}}");
        var iconEntry = archive.CreateEntry("icon.png");
        using (var stream = iconEntry.Open())
            stream.Write(icon);
        var assemblyEntry = archive.CreateEntry("BepInEx/core/Relay.Tests.dll");
        using (var stream = assemblyEntry.Open())
        using (var assembly = File.OpenRead(typeof(ModConflictUnityTests).Assembly.Location))
            assembly.CopyTo(stream);
        return path;
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "RelayUnityConflictTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
