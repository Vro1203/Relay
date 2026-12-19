using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;

namespace Relay.Infrastructure.Storage;

public sealed class ModConflictService(AppDataPaths paths) : IModConflictService
{
    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public async Task<ModConflictSnapshot> RefreshAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);

        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await SqliteModConflictStore.RefreshGameAsync(
            connection,
            transaction,
            gameId,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetSnapshotAsync(gameId, cancellationToken);
    }

    public async Task<ModConflictSnapshot> RefreshModAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default)
    {
        return await RefreshAsync(gameId, cancellationToken);
    }

    public async Task<(ModConflictSnapshot Snapshot, IReadOnlyDictionary<Guid, bool> Activity)> RefreshWithoutPersistingAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await SqliteModConflictStore.RefreshGameAsync(
            connection, transaction, gameId, cancellationToken);
        var snapshot = await SqliteModConflictStore.ReadSnapshotAsync(
            connection, gameId, cancellationToken, transaction);
        var activity = new Dictionary<Guid, bool>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT Id, Status FROM Mods WHERE GameId = $gameId;";
            command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                activity.Add(Guid.Parse(reader.GetString(0)),
                    reader.GetString(1).Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase));
            }
        }
        await transaction.RollbackAsync(CancellationToken.None);
        return (snapshot, activity);
    }

    public async Task<ModConflictSnapshot> GetSnapshotAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await SqliteModConflictStore.ReadSnapshotAsync(
            connection,
            gameId,
            cancellationToken);
    }

    public async Task RemoveModAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (var deleteIndex = connection.CreateCommand())
        {
            deleteIndex.Transaction = transaction;
            deleteIndex.CommandText = """
                DELETE FROM ModFileIndex
                WHERE GameId = $gameId AND ModId = $modId;
                """;
            deleteIndex.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            deleteIndex.Parameters.AddWithValue("$modId", modId.ToString("D"));
            await deleteIndex.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var deleteEdges = connection.CreateCommand())
        {
            deleteEdges.Transaction = transaction;
            deleteEdges.CommandText = """
                DELETE FROM ModConflictEdges
                WHERE GameId = $gameId
                  AND Id IN (
                    SELECT EdgeId FROM ModConflictMembers WHERE ModId = $modId
                  );
                """;
            deleteEdges.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            deleteEdges.Parameters.AddWithValue("$modId", modId.ToString("D"));
            await deleteEdges.ExecuteNonQueryAsync(cancellationToken);
        }

        await SqliteModConflictStore.RefreshGameAsync(
            connection,
            transaction,
            gameId,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
