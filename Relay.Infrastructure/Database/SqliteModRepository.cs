using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

public sealed class SqliteModRepository(AppDataPaths paths) : IModRepository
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
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, GameId, Name, Version, ArchivePath, ArchiveSize, Format,
                   ModType, Status, CopiedFilesJson, BackupFilesJson, DeploymentFilesJson,
                   DeploymentMethod, ErrorMessage, AddedAt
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
                AddedAt = DateTimeOffset.Parse(reader.GetString(14))
            });
        }
        return mods;
    }

    public async Task UpsertAsync(Mod mod, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Mods (Id, GameId, Name, Version, ArchivePath, ArchiveSize, Format,
                              ModType, Status, CopiedFilesJson, BackupFilesJson,
                              DeploymentFilesJson, DeploymentMethod, ErrorMessage, AddedAt)
            VALUES ($id, $gameId, $name, $version, $archivePath, $archiveSize, $format,
                    $modType, $status, $copiedFilesJson, $backupFilesJson,
                    $deploymentFilesJson, $deploymentMethod, $errorMessage, $addedAt)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                ArchivePath = excluded.ArchivePath,
                ArchiveSize = excluded.ArchiveSize,
                Format = excluded.Format,
                ModType = excluded.ModType,
                Status = excluded.Status,
                CopiedFilesJson = excluded.CopiedFilesJson,
                BackupFilesJson = excluded.BackupFilesJson,
                DeploymentFilesJson = excluded.DeploymentFilesJson,
                DeploymentMethod = excluded.DeploymentMethod,
                ErrorMessage = excluded.ErrorMessage;
            """;
        command.Parameters.AddWithValue("$id", mod.Id.ToString("D"));
        command.Parameters.AddWithValue("$gameId", mod.GameId.ToString("D"));
        command.Parameters.AddWithValue("$name", mod.Name);
        command.Parameters.AddWithValue("$version", DBNull.Value);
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
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Mods WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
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
