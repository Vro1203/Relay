using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModConflictUnrealTests
{
    [Fact]
    public async Task UnrealArchive_DetectsAssetsPluginsAndIniConflictsConservatively()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "UE fixture",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "UE"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);

            var first = CreateUnrealMod(game.Id, "UE A", "AKTYWNY");
            var second = CreateUnrealMod(game.Id, "UE B", "AKTYWNY");
            first = first with
            {
                ArchivePath = CreateUnrealZip(
                    root,
                    first.Id,
                    "Content/Maps/Main.umap",
                    "first",
                    "[/Script/Engine.RendererSettings]\nr.DynamicValue=1\n",
                    """{"FriendlyName":"TestPlugin","EngineVersion":"5.4"}""")
            };
            second = second with
            {
                ArchivePath = CreateUnrealZip(
                    root,
                    second.Id,
                    "Content/Maps/Main.umap",
                    "second",
                    "[/Script/Engine.RendererSettings]\nr.DynamicValue=2\n",
                    """{"FriendlyName":"TestPlugin","EngineVersion":"5.5"}""")
            };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.Contains(snapshot.Edges, edge =>
                edge.State == ModConflictState.FileConflict
                && edge.ModIds.Contains(first.Id)
                && edge.ModIds.Contains(second.Id));
            Assert.Contains(snapshot.Edges, edge =>
                edge.State == ModConflictState.PotentialConflict
                && edge.Source == "UnrealPackageOrArchive"
                && edge.ModIds.Contains(first.Id)
                && edge.ModIds.Contains(second.Id));

            second = second with
            {
                ArchivePath = CreateUnrealZip(
                    root,
                    second.Id,
                    "Other/Maps/Main.umap",
                    "second",
                    "[/Script/Engine.RendererSettings]\nr.DynamicValue=2\n",
                    """{"FriendlyName":"TestPlugin","EngineVersion":"5.5"}""")
            };
            await repository.UpsertAsync(second);
            snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.DoesNotContain(snapshot.Edges, edge =>
                edge.ProblemPaths.Any(path =>
                    path.Equals("/Game/Content/Maps/Main.umap", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task UnrealIni_OnlyComparesKeysWithinTheSameSection()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "UE INI sections",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "UE"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateUnrealMod(game.Id, "First", "AKTYWNY");
            var second = CreateUnrealMod(game.Id, "Second", "AKTYWNY");
            first = first with
            {
                ArchivePath = CreateUnrealZip(root, first.Id, "First.umap", "first",
                    "[Graphics]\nQuality=1\n[Audio]\nVolume=1\n;Ignored=1\n", "{}")
            };
            second = second with
            {
                ArchivePath = CreateUnrealZip(root, second.Id, "Second.umap", "second",
                    "[Audio]\nQuality=2\nVolume=2\n;Ignored=2\n", "{}")
            };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            var iniPaths = snapshot.Edges.SelectMany(edge => edge.ProblemPaths)
                .Where(path => path.StartsWith("ini://", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            Assert.Contains(iniPaths, path => path.EndsWith("/Audio/Volume", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(iniPaths, path => path.EndsWith("/Audio/Quality", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(iniPaths, path => path.Contains("/Default/", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(iniPaths, path => path.Contains(";Ignored", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData("Quality=1\nQuality=2", true)]
    [InlineData("Quality=1\nQuality=1", false)]
    public async Task UnrealIni_ConflictingDuplicateKeysRemainUnknown(string entries, bool uncertain)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "UE INI duplicates",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "UE"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateUnrealMod(game.Id, "First", "AKTYWNY");
            var second = CreateUnrealMod(game.Id, "Second", "AKTYWNY");
            first = first with
            {
                ArchivePath = CreateUnrealZip(root, first.Id, "First.umap", "first",
                    $"[Graphics]\n{entries}\n", "{}")
            };
            second = second with
            {
                ArchivePath = CreateUnrealZip(root, second.Id, "Second.umap", "second",
                    "[Graphics]\nQuality=1\n", "{}")
            };
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.Equal(uncertain, snapshot.Edges.Any(edge =>
                edge.State == ModConflictState.Unknown
                && edge.ModIds.Contains(first.Id)
                && edge.ModIds.Contains(second.Id)
                && edge.ProblemPaths.Any(path => path.EndsWith("/Graphics/Quality", StringComparison.OrdinalIgnoreCase))));

            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT AnalysisStatus FROM ModUnrealResourceIndex
                WHERE ModId = $mod AND ResourcePath LIKE 'ini://%/Graphics/Quality';
                """;
            command.Parameters.AddWithValue("$mod", first.Id.ToString("D"));
            Assert.Equal(uncertain ? "Unknown" : "PotentialConflict", await command.ExecuteScalarAsync());
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task UnrealPakAndUtocIncompleteDataRemainUnknown()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "UE containers",
                InstallPath = Path.Combine(root, "game"),
                EngineStatus = "UE"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);

            var pakMod = CreateUnrealMod(game.Id, "PAK", "AKTYWNY");
            pakMod = pakMod with { ArchivePath = CreatePak(root, pakMod.Id) };
            await repository.UpsertAsync(pakMod);

            var utocMod = CreateUnrealMod(game.Id, "UTOC", "WYŁĄCZONY");
            utocMod = utocMod with { ArchivePath = CreateUtoc(root, utocMod.Id) };
            await repository.UpsertAsync(utocMod);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            Assert.NotNull(snapshot.Files);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static Mod CreateUnrealMod(Guid gameId, string name, string status)
    {
        var id = Guid.NewGuid();
        return new Mod
        {
            Id = id,
            GameId = gameId,
            Name = name,
            Status = status,
            ModType = "Unreal Mod",
            Identity = new ModIdentity
            {
                RelayModId = id,
                GameId = gameId,
                Name = name,
                Engine = "Unreal Engine",
                ContentSha256 = new string('c', 64),
                ArchiveSha256 = new string('d', 64),
                WorkContentSignature = "work",
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow
            }
        };
    }

    private static string CreateUnrealZip(
        string root,
        Guid modId,
        string assetPath,
        string assetContent,
        string iniContent,
        string pluginJson)
    {
        var path = Path.Combine(root, $"{modId:N}.zip");
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteZipEntry(archive, assetPath, assetContent);
        WriteZipEntry(archive, "Config/DefaultGame.ini", iniContent);
        WriteZipEntry(archive, "Plugins/TestPlugin/TestPlugin.uplugin", pluginJson);
        return path;
    }

    private static void WriteZipEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static string CreatePak(string root, Guid modId)
    {
        var path = Path.Combine(root, $"{modId:N}.pak");
        using var stream = File.Create(path);
        var data = new byte[44];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 0x5A6F12E1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 11);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8, 8), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16, 8), 0);
        stream.Write(data);
        stream.Write(System.Text.Encoding.UTF8.GetBytes("/Game/Content/Maps/Main.umap"));
        return path;
    }

    private static string CreateUtoc(string root, Guid modId)
    {
        var stem = Path.Combine(root, $"{modId:N}");
        var utoc = stem + ".utoc";
        var ucas = stem + ".ucas";
        File.WriteAllBytes(utoc, new byte[128]);
        File.WriteAllBytes(ucas, new byte[128]);
        return utoc;
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "RelayUnrealConflictTests",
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
