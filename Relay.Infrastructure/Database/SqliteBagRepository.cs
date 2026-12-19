using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

public sealed class SqliteBagRepository(AppDataPaths paths) : IBagRepository
{
    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public async Task<IReadOnlyList<Bag>> GetByGameAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        await RefreshStatesAsync(gameId, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadBagsAsync(connection, null, gameId, cancellationToken);
    }

    public async Task<Bag?> GetAsync(
        Guid bagId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT GameId FROM Bags WHERE Id = $bagId;";
        command.Parameters.AddWithValue("$bagId", bagId.ToString("D"));
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is not string gameIdText)
            return null;
        await RefreshStatesAsync(Guid.Parse(gameIdText), cancellationToken);
        await using var refreshed = await OpenAsync(cancellationToken);
        var bags = await ReadBagsAsync(refreshed, null, Guid.Parse(gameIdText), cancellationToken);
        return bags.SingleOrDefault(bag => bag.Id == bagId);
    }

    public async Task<Bag> UpsertAsync(
        Bag bag,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bag);
        if (bag.Id == Guid.Empty || bag.GameId == Guid.Empty)
            throw new ArgumentException("BAG musi mieć identyfikator i identyfikator gry.");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (var gameCommand = connection.CreateCommand())
        {
            gameCommand.Transaction = transaction;
            gameCommand.CommandText = "SELECT COUNT(*) FROM Games WHERE Id = $gameId;";
            gameCommand.Parameters.AddWithValue("$gameId", bag.GameId.ToString("D"));
            if ((long)(await gameCommand.ExecuteScalarAsync(cancellationToken) ?? 0) == 0)
                throw new KeyNotFoundException($"Nie znaleziono gry o identyfikatorze {bag.GameId}.");
        }

        if (bag.IsActive)
        {
            await using var deactivate = connection.CreateCommand();
            deactivate.Transaction = transaction;
            deactivate.CommandText = "UPDATE Bags SET IsActive = 0, ModifiedAt = ModifiedAt WHERE GameId = $gameId;";
            deactivate.Parameters.AddWithValue("$gameId", bag.GameId.ToString("D"));
            await deactivate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var bagCommand = connection.CreateCommand())
        {
            bagCommand.Transaction = transaction;
            bagCommand.CommandText = """
                INSERT INTO Bags (Id, GameId, Name, IsActive, CreatedAt, ModifiedAt)
                VALUES ($id, $gameId, $name, $isActive, $createdAt, $modifiedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    GameId = excluded.GameId,
                    Name = excluded.Name,
                    IsActive = excluded.IsActive,
                    ModifiedAt = excluded.ModifiedAt;
                """;
            bagCommand.Parameters.AddWithValue("$id", bag.Id.ToString("D"));
            bagCommand.Parameters.AddWithValue("$gameId", bag.GameId.ToString("D"));
            bagCommand.Parameters.AddWithValue("$name", bag.Name);
            bagCommand.Parameters.AddWithValue("$isActive", bag.IsActive ? 1 : 0);
            bagCommand.Parameters.AddWithValue("$createdAt", bag.CreatedAt.ToString("O"));
            bagCommand.Parameters.AddWithValue("$modifiedAt", bag.ModifiedAt.ToString("O"));
            await bagCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var deleteEntries = connection.CreateCommand())
        {
            deleteEntries.Transaction = transaction;
            deleteEntries.CommandText = "DELETE FROM BagMods WHERE BagId = $bagId;";
            deleteEntries.Parameters.AddWithValue("$bagId", bag.Id.ToString("D"));
            await deleteEntries.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var entry in bag.Mods)
        {
            await using var entryCommand = connection.CreateCommand();
            entryCommand.Transaction = transaction;
            entryCommand.CommandText = """
                INSERT INTO BagMods (
                    BagId, ModId, SavedName, SavedVersion, IsActive, LoadOrder, ArchiveSha256, State
                ) VALUES (
                    $bagId, $modId, $savedName, $savedVersion, $isActive, $loadOrder, $archiveSha256, $state
                );
                """;
            entryCommand.Parameters.AddWithValue("$bagId", bag.Id.ToString("D"));
            entryCommand.Parameters.AddWithValue("$modId", entry.ModId.ToString("D"));
            entryCommand.Parameters.AddWithValue("$savedName", entry.SavedName);
            entryCommand.Parameters.AddWithValue("$savedVersion", (object?)entry.SavedVersion ?? DBNull.Value);
            entryCommand.Parameters.AddWithValue("$isActive", entry.IsActive ? 1 : 0);
            entryCommand.Parameters.AddWithValue("$loadOrder", (object?)entry.LoadOrder ?? DBNull.Value);
            entryCommand.Parameters.AddWithValue("$archiveSha256", (object?)entry.ArchiveSha256 ?? DBNull.Value);
            entryCommand.Parameters.AddWithValue("$state", entry.State.ToString());
            await entryCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return bag;
    }

    public async Task<bool> DeleteAsync(
        Guid bagId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Bags WHERE Id = $bagId;";
        command.Parameters.AddWithValue("$bagId", bagId.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task SetActiveAsync(
        Guid gameId,
        Guid? bagId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var deactivate = connection.CreateCommand())
        {
            deactivate.Transaction = transaction;
            deactivate.CommandText = "UPDATE Bags SET IsActive = 0 WHERE GameId = $gameId;";
            deactivate.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await deactivate.ExecuteNonQueryAsync(cancellationToken);
        }
        if (bagId.HasValue)
        {
            await using var activate = connection.CreateCommand();
            activate.Transaction = transaction;
            activate.CommandText = """
                UPDATE Bags SET IsActive = 1, ModifiedAt = $modifiedAt
                WHERE Id = $bagId AND GameId = $gameId;
                """;
            activate.Parameters.AddWithValue("$bagId", bagId.Value.ToString("D"));
            activate.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            activate.Parameters.AddWithValue("$modifiedAt", DateTimeOffset.UtcNow.ToString("O"));
            if (await activate.ExecuteNonQueryAsync(cancellationToken) == 0)
                throw new InvalidOperationException("BAG nie należy do wskazanej gry.");
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<BagSwitchState?> GetSwitchStateAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ActiveBagId, PreviousSnapshotId
            FROM BagSwitchStates
            WHERE GameId = $gameId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new BagSwitchState
        {
            GameId = gameId,
            ActiveBagId = reader.IsDBNull(0) ? null : Guid.Parse(reader.GetString(0)),
            PreviousSnapshotId = reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1))
        };
    }

    public async Task SaveSwitchStateAsync(
        Guid gameId,
        Guid? activeBagId,
        Guid? previousSnapshotId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO BagSwitchStates (GameId, ActiveBagId, PreviousSnapshotId, UpdatedAt)
            VALUES ($gameId, $activeBagId, $previousSnapshotId, $updatedAt)
            ON CONFLICT(GameId) DO UPDATE SET
                ActiveBagId = excluded.ActiveBagId,
                PreviousSnapshotId = excluded.PreviousSnapshotId,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$activeBagId", (object?)activeBagId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$previousSnapshotId", (object?)previousSnapshotId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetActiveStateAsync(
        Guid gameId,
        Guid? bagId,
        Guid? previousSnapshotId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (var deactivate = connection.CreateCommand())
        {
            deactivate.Transaction = transaction;
            deactivate.CommandText = "UPDATE Bags SET IsActive = 0 WHERE GameId = $gameId;";
            deactivate.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await deactivate.ExecuteNonQueryAsync(cancellationToken);
        }

        if (bagId.HasValue)
        {
            await using var activate = connection.CreateCommand();
            activate.Transaction = transaction;
            activate.CommandText = """
                UPDATE Bags
                SET IsActive = 1, ModifiedAt = $modifiedAt
                WHERE Id = $bagId AND GameId = $gameId;
                """;
            activate.Parameters.AddWithValue("$bagId", bagId.Value.ToString("D"));
            activate.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            activate.Parameters.AddWithValue("$modifiedAt", DateTimeOffset.UtcNow.ToString("O"));
            if (await activate.ExecuteNonQueryAsync(cancellationToken) == 0)
                throw new InvalidOperationException("BAG nie należy do wskazanej gry.");
        }

        await using (var state = connection.CreateCommand())
        {
            state.Transaction = transaction;
            state.CommandText = """
                INSERT INTO BagSwitchStates (GameId, ActiveBagId, PreviousSnapshotId, UpdatedAt)
                VALUES ($gameId, $activeBagId, $previousSnapshotId, $updatedAt)
                ON CONFLICT(GameId) DO UPDATE SET
                    ActiveBagId = excluded.ActiveBagId,
                    PreviousSnapshotId = excluded.PreviousSnapshotId,
                    UpdatedAt = excluded.UpdatedAt;
                """;
            state.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            state.Parameters.AddWithValue("$activeBagId", (object?)bagId?.ToString("D") ?? DBNull.Value);
            state.Parameters.AddWithValue("$previousSnapshotId", (object?)previousSnapshotId?.ToString("D") ?? DBNull.Value);
            state.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            await state.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RefreshStatesAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var currentMods = new Dictionary<Guid, (string? Version, string? ArchivePath)>();
        await using (var modsCommand = connection.CreateCommand())
        {
            modsCommand.Transaction = transaction;
            modsCommand.CommandText = "SELECT Id, Version, ArchivePath FROM Mods WHERE GameId = $gameId;";
            modsCommand.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await using var reader = await modsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                currentMods[Guid.Parse(reader.GetString(0))] =
                    (reader.IsDBNull(1) ? null : reader.GetString(1),
                     reader.IsDBNull(2) ? null : reader.GetString(2));
        }

        await using (var entriesCommand = connection.CreateCommand())
        {
            entriesCommand.Transaction = transaction;
            entriesCommand.CommandText = """
                SELECT bm.BagId, bm.ModId, bm.SavedVersion, bm.ArchiveSha256
                FROM BagMods bm
                JOIN Bags b ON b.Id = bm.BagId
                WHERE b.GameId = $gameId;
                """;
            entriesCommand.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            var entries = new List<(Guid BagId, Guid ModId, string? SavedVersion, string? SavedHash)>();
            await using var reader = await entriesCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                entries.Add((
                    Guid.Parse(reader.GetString(0)),
                    Guid.Parse(reader.GetString(1)),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));

            foreach (var entry in entries)
            {
                BagModState state;
                if (!currentMods.TryGetValue(entry.ModId, out var mod))
                {
                    state = BagModState.Removed;
                }
                else if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
                {
                    state = BagModState.Missing;
                }
                else
                {
                    var changed = !string.Equals(entry.SavedVersion, mod.Version, StringComparison.Ordinal);
                    if (!string.IsNullOrWhiteSpace(entry.SavedHash))
                    {
                        var currentHash = await CalculateSha256Async(mod.ArchivePath, cancellationToken);
                        changed |= !string.Equals(entry.SavedHash, currentHash, StringComparison.OrdinalIgnoreCase);
                    }
                    state = changed ? BagModState.Updated : BagModState.Available;
                }

                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE BagMods SET State = $state
                    WHERE BagId = $bagId AND ModId = $modId;
                    """;
                update.Parameters.AddWithValue("$state", state.ToString());
                update.Parameters.AddWithValue("$bagId", entry.BagId.ToString("D"));
                update.Parameters.AddWithValue("$modId", entry.ModId.ToString("D"));
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<Bag>> ReadBagsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid gameId,
        CancellationToken cancellationToken)
    {
        var bags = new List<Bag>();
        Guid? activeBagId = null;
        await using (var stateCommand = connection.CreateCommand())
        {
            stateCommand.Transaction = transaction;
            stateCommand.CommandText = """
                SELECT ActiveBagId
                FROM BagSwitchStates
                WHERE GameId = $gameId;
                """;
            stateCommand.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            var stateValue = await stateCommand.ExecuteScalarAsync(cancellationToken);
            if (stateValue is string activeId)
                activeBagId = Guid.Parse(activeId);
        }
        await using var bagCommand = connection.CreateCommand();
        bagCommand.Transaction = transaction;
        bagCommand.CommandText = """
            SELECT Id, Name, IsActive, CreatedAt, ModifiedAt
            FROM Bags
            WHERE GameId = $gameId
            ORDER BY Name COLLATE NOCASE;
            """;
        bagCommand.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        await using (var bagReader = await bagCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await bagReader.ReadAsync(cancellationToken))
            {
                var bagId = Guid.Parse(bagReader.GetString(0));
                var entries = await ReadEntriesAsync(connection, transaction, bagId, cancellationToken);
                var isOutOfSync = bagId == activeBagId
                    && await HasManualActivityMismatchAsync(
                        connection,
                        transaction,
                        gameId,
                        entries,
                        cancellationToken);
                bags.Add(new Bag
                {
                    Id = bagId,
                    GameId = gameId,
                    Name = bagReader.GetString(1),
                    IsActive = bagReader.GetInt64(2) != 0,
                    IsOutOfSync = isOutOfSync,
                    Mods = entries,
                    CreatedAt = DateTimeOffset.Parse(bagReader.GetString(3)),
                    ModifiedAt = DateTimeOffset.Parse(bagReader.GetString(4))
                });
            }
        }
        return bags;
    }

    private static async Task<IReadOnlyList<BagModEntry>> ReadEntriesAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid bagId,
        CancellationToken cancellationToken)
    {
        var entries = new List<BagModEntry>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ModId, SavedName, SavedVersion, IsActive, LoadOrder, ArchiveSha256, State
            FROM BagMods
            WHERE BagId = $bagId
            ORDER BY LoadOrder, SavedName COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$bagId", bagId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var stateText = reader.GetString(6);
            Enum.TryParse<BagModState>(stateText, out var state);
            entries.Add(new BagModEntry
            {
                ModId = Guid.Parse(reader.GetString(0)),
                SavedName = reader.GetString(1),
                SavedVersion = reader.IsDBNull(2) ? null : reader.GetString(2),
                IsActive = reader.GetInt64(3) != 0,
                LoadOrder = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                ArchiveSha256 = reader.IsDBNull(5) ? null : reader.GetString(5),
                State = state
            });
        }
        return entries;
    }

    private static async Task<bool> HasManualActivityMismatchAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid gameId,
        IReadOnlyList<BagModEntry> bagEntries,
        CancellationToken cancellationToken)
    {
        var desiredByModId = bagEntries.ToDictionary(entry => entry.ModId, entry => entry.IsActive);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, Status
            FROM Mods
            WHERE GameId = $gameId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var modId = Guid.Parse(reader.GetString(0));
            var status = reader.IsDBNull(1) ? "WYŁĄCZONY" : reader.GetString(1);
            var isActive = string.Equals(status, "AKTYWNY", StringComparison.OrdinalIgnoreCase);
            var desired = desiredByModId.TryGetValue(modId, out var savedState) && savedState;
            if (isActive != desired)
                return true;
        }
        return false;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static async Task<string?> CalculateSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return null;
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }
}
