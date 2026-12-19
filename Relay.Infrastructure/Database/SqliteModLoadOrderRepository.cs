using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

public sealed class SqliteModLoadOrderRepository(AppDataPaths paths) : IModLoadOrderRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public async Task<ModLoadOrderRecord?> GetAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        if (gameId == Guid.Empty)
            throw new ArgumentException("Id gry nie może być pusty.", nameof(gameId));
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ResultJson
            FROM ModLoadOrderResults
            WHERE GameId = $gameId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is not string json)
            return null;

        var record = JsonSerializer.Deserialize<ModLoadOrderRecord>(json, JsonOptions)
            ?? throw new JsonException($"Nie można odczytać kolejności ładowania gry {gameId:D}.");
        if (record.GameId != gameId)
            throw new InvalidDataException("Zapis kolejności ładowania wskazuje inną grę.");
        return record;
    }

    public async Task SaveAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModLoadOrderRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(record);
        if (record.GameId != game.Id
            || mods.Any(mod => mod.GameId != game.Id)
            || record.GameId == Guid.Empty)
        {
            throw new ArgumentException("Zapis kolejności ładowania musi dotyczyć jednej gry.");
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
            cancellationToken);
        var currentSnapshot = await ModDependencyCheckService.CaptureSnapshotAsync(
            connection,
            transaction,
            game,
            mods,
            cancellationToken);
        if (!string.Equals(record.Snapshot, currentSnapshot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Dane gry lub modów zmieniły się podczas obliczania kolejności ładowania.");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModLoadOrderResults (GameId, ResultJson, EvaluatedAt)
            VALUES ($gameId, $resultJson, $evaluatedAt)
            ON CONFLICT(GameId) DO UPDATE SET
                ResultJson = excluded.ResultJson,
                EvaluatedAt = excluded.EvaluatedAt;
            """;
        command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
        command.Parameters.AddWithValue("$resultJson", JsonSerializer.Serialize(record, JsonOptions));
        command.Parameters.AddWithValue("$evaluatedAt", record.EvaluatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
