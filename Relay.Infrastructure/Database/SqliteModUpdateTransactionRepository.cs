using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

public sealed class SqliteModUpdateTransactionRepository(AppDataPaths paths)
    : IModUpdateTransactionRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public async Task SaveAsync(
        ModUpdateTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ModUpdateTransactions (
                TransactionId, GameId, ModId, State, TransactionJson, StartedAt, UpdatedAt)
            VALUES (
                $transactionId, $gameId, $modId, $state, $transactionJson, $startedAt, $updatedAt)
            ON CONFLICT(TransactionId) DO UPDATE SET
                State = excluded.State,
                TransactionJson = excluded.TransactionJson,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$transactionId", transaction.Id.ToString("D"));
        command.Parameters.AddWithValue("$gameId", transaction.GameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", transaction.ModId.ToString("D"));
        command.Parameters.AddWithValue("$state", transaction.State.ToString());
        command.Parameters.AddWithValue("$transactionJson", JsonSerializer.Serialize(transaction, JsonOptions));
        command.Parameters.AddWithValue("$startedAt", transaction.StartedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", transaction.UpdatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ModUpdateTransaction>> GetPendingAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TransactionJson
            FROM ModUpdateTransactions
            WHERE State IN ($prepared, $mutating, $recoveryFailed)
            ORDER BY StartedAt;
            """;
        command.Parameters.AddWithValue("$prepared", ModUpdateTransactionState.Prepared.ToString());
        command.Parameters.AddWithValue("$mutating", ModUpdateTransactionState.Mutating.ToString());
        command.Parameters.AddWithValue("$recoveryFailed", ModUpdateTransactionState.RecoveryFailed.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var transactions = new List<ModUpdateTransaction>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var transaction = JsonSerializer.Deserialize<ModUpdateTransaction>(
                reader.GetString(0),
                JsonOptions);
            if (transaction is null)
                throw new InvalidDataException("A persisted mod-update transaction is empty.");
            transactions.Add(transaction);
        }
        return transactions;
    }

    public async Task<ModUpdateTransaction?> GetLatestCompletedAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TransactionJson
            FROM ModUpdateTransactions
            WHERE GameId = $gameId AND ModId = $modId
              AND State IN ($completed, $recovered)
            ORDER BY UpdatedAt DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        command.Parameters.AddWithValue("$completed", ModUpdateTransactionState.Completed.ToString());
        command.Parameters.AddWithValue("$recovered", ModUpdateTransactionState.Recovered.ToString());
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (value is null)
            return null;
        return JsonSerializer.Deserialize<ModUpdateTransaction>(value, JsonOptions)
            ?? throw new InvalidDataException("A persisted mod-update transaction is empty.");
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
