using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;
using System.Text.Json;

namespace Relay.Infrastructure.Database;

public sealed class SqliteModRepository(AppDataPaths paths) : IModRepository, IModDependencyGraphRepository
{
    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public async Task<IReadOnlyList<Mod>> GetByGameAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadModsAsync(connection, null, gameId, cancellationToken);
    }

    public async Task<ModDependencyGraphSnapshot> GetDependencyGraphSnapshotAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var mods = await ReadModsAsync(connection, transaction, gameId, cancellationToken);
        var sources = new List<ModDependencyGraphSource>();
        await using (var sourceCommand = connection.CreateCommand())
        {
            sourceCommand.Transaction = transaction;
            sourceCommand.CommandText = """
                SELECT SourceModId, ContentSha256, AnalysisStatus, AnalyzedAt, DiagnosticsJson
                FROM ModDependencyGraphSources
                WHERE GameId = $gameId
                ORDER BY SourceModId;
                """;
            sourceCommand.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await using var reader = await sourceCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!Enum.TryParse<ModDependencyAnalysisStatus>(reader.GetString(2), out var status))
                    throw new InvalidDataException($"Nieznany status analizy grafu: {reader.GetString(2)}.");
                sources.Add(new ModDependencyGraphSource
                {
                    GameId = gameId,
                    SourceModId = Guid.Parse(reader.GetString(0)),
                    ContentSha256 = reader.GetString(1),
                    Status = status,
                    AnalyzedAt = reader.IsDBNull(3)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(3)),
                    Diagnostics = JsonSerializer.Deserialize<IReadOnlyList<string>>(reader.GetString(4))
                        ?? throw new JsonException("Nie można odczytać diagnostyki grafu zależności.")
                });
            }
        }

        var declarations = new List<ModDependencyGraphDeclaration>();
        await using (var declarationCommand = connection.CreateCommand())
        {
            declarationCommand.Transaction = transaction;
            declarationCommand.CommandText = """
                SELECT SourceModId, DeclarationJson
                FROM ModDependencyGraphDeclarations
                WHERE GameId = $gameId
                ORDER BY SourceModId, DeclarationIndex;
                """;
            declarationCommand.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await using var reader = await declarationCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                declarations.Add(new ModDependencyGraphDeclaration
                {
                    GameId = gameId,
                    SourceModId = Guid.Parse(reader.GetString(0)),
                    Declaration = JsonSerializer.Deserialize<ModDependencyDeclaration>(reader.GetString(1))
                        ?? throw new JsonException("Nie można odczytać deklaracji grafu zależności.")
                });
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new ModDependencyGraphSnapshot
        {
            GameId = gameId,
            Mods = mods,
            Sources = sources,
            Declarations = declarations
        };
    }

    public async Task UpsertAsync(Mod mod, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Mods (Id, GameId, Name, Version, ArchivePath, ArchiveSize, Format,
                              ModType, Status, CopiedFilesJson, BackupFilesJson,
                              DeploymentFilesJson, DeploymentMethod, ErrorMessage, AddedAt, IdentityJson)
            VALUES ($id, $gameId, $name, $version, $archivePath, $archiveSize, $format,
                    $modType, $status, $copiedFilesJson, $backupFilesJson,
                    $deploymentFilesJson, $deploymentMethod, $errorMessage, $addedAt, $identityJson)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                Version = excluded.Version,
                ArchivePath = excluded.ArchivePath,
                ArchiveSize = excluded.ArchiveSize,
                Format = excluded.Format,
                ModType = excluded.ModType,
                Status = excluded.Status,
                CopiedFilesJson = excluded.CopiedFilesJson,
                BackupFilesJson = excluded.BackupFilesJson,
                DeploymentFilesJson = excluded.DeploymentFilesJson,
                DeploymentMethod = excluded.DeploymentMethod,
                ErrorMessage = excluded.ErrorMessage,
                IdentityJson = excluded.IdentityJson;
            """;
        command.Parameters.AddWithValue("$id", mod.Id.ToString("D"));
        command.Parameters.AddWithValue("$gameId", mod.GameId.ToString("D"));
        command.Parameters.AddWithValue("$name", mod.Name);
        command.Parameters.AddWithValue("$version", (object?)mod.Version ?? DBNull.Value);
        command.Parameters.AddWithValue("$archivePath", (object?)mod.ArchivePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$archiveSize", mod.ArchiveSize);
        command.Parameters.AddWithValue("$format", mod.Format);
        command.Parameters.AddWithValue("$modType", mod.ModType);
        command.Parameters.AddWithValue("$status", mod.Status);
        command.Parameters.AddWithValue("$copiedFilesJson", (object?)mod.CopiedFilesJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$backupFilesJson", (object?)mod.BackupFilesJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$deploymentFilesJson", (object?)mod.DeploymentFilesJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$deploymentMethod", mod.DeploymentMethod);
        command.Parameters.AddWithValue("$errorMessage", (object?)mod.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$addedAt", mod.AddedAt.ToString("O"));
        command.Parameters.AddWithValue(
            "$identityJson",
            mod.Identity is null ? DBNull.Value : JsonSerializer.Serialize(mod.Identity));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await SqliteModDependencyGraphStore.SyncSourceAsync(
            connection,
            transaction,
            mod,
            cancellationToken);
        await using (var invalidate = connection.CreateCommand())
        {
            invalidate.Transaction = transaction;
            invalidate.CommandText = """
                DELETE FROM ModDependencyCheckResults WHERE GameId = $gameId;
                DELETE FROM ModLoadOrderResults WHERE GameId = $gameId;
                DELETE FROM ModCompatibilityResults WHERE GameId = $gameId;
                """;
            invalidate.Parameters.AddWithValue("$gameId", mod.GameId.ToString("D"));
            await invalidate.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        Guid? gameId;
        await using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = "SELECT GameId FROM Mods WHERE Id = $id;";
            lookup.Parameters.AddWithValue("$id", id.ToString("D"));
            var value = await lookup.ExecuteScalarAsync(cancellationToken);
            gameId = value is string gameIdText ? Guid.Parse(gameIdText) : null;
        }
        if (gameId.HasValue)
        {
            await using var invalidate = connection.CreateCommand();
            invalidate.Transaction = transaction;
            invalidate.CommandText = """
                DELETE FROM ModDependencyCheckResults WHERE GameId = $gameId;
                DELETE FROM ModLoadOrderResults WHERE GameId = $gameId;
                DELETE FROM ModCompatibilityResults WHERE GameId = $gameId;
                """;
            invalidate.Parameters.AddWithValue("$gameId", gameId.Value.ToString("D"));
            await invalidate.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Mods WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        await transaction.CommitAsync(cancellationToken);
        return deleted;
    }

    private static async Task<IReadOnlyList<Mod>> ReadModsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid gameId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, GameId, Name, Version, ArchivePath, ArchiveSize, Format,
                   ModType, Status, CopiedFilesJson, BackupFilesJson, DeploymentFilesJson,
                   DeploymentMethod, ErrorMessage, AddedAt, IdentityJson
            FROM Mods
            WHERE GameId = $gameId
            ORDER BY Name COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var mods = new List<Mod>();
        while (await reader.ReadAsync(cancellationToken))
        {
            mods.Add(new Mod
            {
                Id = Guid.Parse(reader.GetString(0)),
                GameId = Guid.Parse(reader.GetString(1)),
                Name = reader.GetString(2),
                Version = reader.IsDBNull(3) ? null : reader.GetString(3),
                ArchivePath = reader.IsDBNull(4) ? null : reader.GetString(4),
                ArchiveSize = reader.GetInt64(5),
                Format = reader.GetString(6),
                ModType = reader.GetString(7),
                Status = reader.GetString(8),
                CopiedFilesJson = reader.IsDBNull(9) ? null : reader.GetString(9),
                BackupFilesJson = reader.IsDBNull(10) ? null : reader.GetString(10),
                DeploymentFilesJson = reader.IsDBNull(11) ? null : reader.GetString(11),
                DeploymentMethod = reader.IsDBNull(12) ? "Nieznana" : reader.GetString(12),
                ErrorMessage = reader.IsDBNull(13) ? null : reader.GetString(13),
                AddedAt = DateTimeOffset.Parse(reader.GetString(14)),
                Identity = reader.IsDBNull(15)
                    ? null
                    : JsonSerializer.Deserialize<ModIdentity>(reader.GetString(15))
            });
        }

        return mods;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }
}
