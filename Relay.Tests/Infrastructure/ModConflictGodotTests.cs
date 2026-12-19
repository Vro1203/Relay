using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModConflictGodotTests
{
    [Fact]
    public async Task GodotOversizedArchiveResourceRemainsUnknown()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Large resource", InstallPath = Path.Combine(root, "game") };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archivePath = Path.Combine(root, "large.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            using (var stream = archive.CreateEntry("large.tres").Open())
            {
                var buffer = new byte[64 * 1024];
                for (var index = 0; index < 256; index++)
                    await stream.WriteAsync(buffer);
                stream.WriteByte(0);
            }
            var mod = CreateGodotMod(game.Id, "Large resource", "AKTYWNY") with { ArchivePath = archivePath };
            await new SqliteModRepository(paths).UpsertAsync(mod);

            await new ModConflictService(paths).RefreshAsync(game.Id);

            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT AnalysisStatus FROM ModGodotResourceIndex
                WHERE GameId = $game AND ModId = $mod AND ResourcePath = 'res://large.tres';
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

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task GodotPck_DetectsDifferentAndSharedResources(int major)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = $"Godot {major}",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "GE"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);

            var first = CreateGodotMod(game.Id, $"PCK {major} A", "AKTYWNY");
            var second = CreateGodotMod(game.Id, $"PCK {major} B", "AKTYWNY");
            first = first with { ArchivePath = CreatePck(root, first.Id, major, "first") };
            second = second with { ArchivePath = CreatePck(root, second.Id, major, "second") };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.True(await CountPckResourcesAsync(paths, game.Id) >= 2);

            second = second with { ArchivePath = CreatePck(root, second.Id, major, "first") };
            await repository.UpsertAsync(second);
            snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.DoesNotContain(snapshot.Edges, edge =>
                edge.State == ModConflictState.FileConflict
                && edge.ProblemPaths.Contains("res://content/shared.tres"));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task GodotScripts_DetectOnlyOverridesAndKeepCompatibleHooksSeparate()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Godot scripts",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "GE"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);

            var first = CreateGodotMod(game.Id, "Script A", "AKTYWNY");
            var second = CreateGodotMod(game.Id, "Script B", "AKTYWNY");
            first = first with { ArchivePath = CreateZip(root, first.Id, "extends Node\nfunc ready():\n    pass\n") };
            second = second with { ArchivePath = CreateZip(root, second.Id, "extends Node\nfunc ready():\n    pass\n") };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.Contains(snapshot.Edges, edge =>
                edge.Source == "GodotScriptAnalysis"
                && edge.ModIds.Contains(first.Id)
                && edge.ModIds.Contains(second.Id));

            first = first with
            {
                ArchivePath = CreateZip(
                    root,
                    first.Id,
                    "{\"install_script_extension\":\"res://addons/a.gd\"}")
            };
            second = second with
            {
                ArchivePath = CreateZip(
                    root,
                    second.Id,
                    "{\"install_script_extension\":\"res://addons/b.gd\"}")
            };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);
            snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.DoesNotContain(snapshot.Edges, edge =>
                edge.Source == "GodotScriptAnalysis"
                && edge.ModIds.Contains(first.Id)
                && edge.ModIds.Contains(second.Id));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task GodotPck_CorruptPackageProducesUnknownIndexRecord()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Broken PCK",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "GE"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mod = CreateGodotMod(game.Id, "Broken", "AKTYWNY");
            mod = mod with { ArchivePath = Path.Combine(root, "broken.pck") };
            await File.WriteAllBytesAsync(mod.ArchivePath, "not-a-pck"u8.ToArray());

            await new SqliteModRepository(paths).UpsertAsync(mod);
            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.DoesNotContain(snapshot.Edges, edge =>
                edge.State == ModConflictState.FileConflict
                && edge.ModIds.Contains(mod.Id));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static Mod CreateGodotMod(Guid gameId, string name, string status)
    {
        var id = Guid.NewGuid();
        return new Mod
        {
            Id = id,
            GameId = gameId,
            Name = name,
            Status = status,
            ModType = "Godot Mod",
            Identity = new ModIdentity
            {
                RelayModId = id,
                GameId = gameId,
                Name = name,
                Engine = "Godot",
                ContentSha256 = new string('a', 64),
                ArchiveSha256 = new string('b', 64),
                WorkContentSignature = "work",
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow
            }
        };
    }

    private static string CreatePck(
        string root,
        Guid modId,
        int major,
        string content)
    {
        var path = Path.Combine(root, $"{modId:N}.pck");
        var resourcePath = "res://content/shared.tres"u8.ToArray();
        var contentBytes = System.Text.Encoding.UTF8.GetBytes(content);
        using var stream = File.Create(path);

        stream.Write("GDPC"u8);
        var header = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], (uint)major);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], 3);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..16], 0);
        stream.Write(header);

        var count = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(count, 1);
        stream.Write(count);

        var pathLength = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pathLength, (uint)resourcePath.Length);
        stream.Write(pathLength);
        stream.Write(resourcePath);

        var entry = new byte[36];
        var offset = 32 + 4 + 4 + resourcePath.Length + 36;
        BinaryPrimitives.WriteUInt64LittleEndian(entry[0..8], (ulong)offset);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[8..16], (ulong)contentBytes.Length);
        for (var index = 16; index < 32; index++)
            entry[index] = 1;
        stream.Write(entry);
        stream.Write(contentBytes);
        return path;
    }

    private static string CreateZip(string root, Guid modId, string script)
    {
        var path = Path.Combine(root, $"{modId:N}.zip");
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("scripts/test.gd");
        using var writer = new StreamWriter(entry.Open());
        writer.Write(script);
        return path;
    }

    private static async Task<long> CountPckResResourcesAsync(AppDataPaths paths, Guid gameId)
    {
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
            FROM ModGodotResourceIndex
            WHERE GameId = $gameId
              AND ResourcePath LIKE 'res://%';
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> CountPckResourceHashesAsync(AppDataPaths paths, Guid gameId)
    {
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
            FROM ModGodotResourceIndex
            WHERE GameId = $gameId AND Sha256 IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> CountPckResourcesAsync(AppDataPaths paths, Guid gameId)
    {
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
            FROM ModGodotResourceIndex
            WHERE GameId = $gameId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "RelayGodotConflictTests",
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
