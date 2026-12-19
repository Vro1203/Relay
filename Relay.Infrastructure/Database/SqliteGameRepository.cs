using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

public sealed class SqliteGameRepository(AppDataPaths paths) : IGameRepository
{
    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        DefaultTimeout = 5
    }.ToString();

    public async Task<IReadOnlyList<Game>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT g.Id, g.Name, g.InstallPath, g.Platform, g.IconPath, g.Version,
                   g.ExecutablePath, g.SourceAppId, g.ProfileId, g.AddedAt,
                   g.EngineName, g.EngineScore, g.EngineStatus,
                   (SELECT COUNT(*) FROM Mods m WHERE m.GameId = g.Id) AS ModCount
            FROM Games g
            ORDER BY g.Name COLLATE NOCASE;
            """;

        var games = new List<Game>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            games.Add(new Game
            {
                Id = Guid.Parse(reader.GetString(0)),
                Name = reader.GetString(1),
                InstallPath = reader.GetString(2),
                Platform = reader.GetString(3),
                IconPath = reader.IsDBNull(4) ? null : reader.GetString(4),
                Version = reader.IsDBNull(5) ? null : reader.GetString(5),
                ExecutablePath = reader.IsDBNull(6) ? null : reader.GetString(6),
                SourceAppId = reader.IsDBNull(7) ? null : reader.GetString(7),
                ProfileId = reader.IsDBNull(8) ? null : reader.GetString(8),
                AddedAt = DateTimeOffset.Parse(reader.GetString(9)),
                EngineName = reader.GetString(10),
                EngineScore = reader.GetInt32(11),
                EngineStatus = reader.GetString(12),
                ModCount = reader.GetInt32(13)
            });
        }

        return games;
    }

    public async Task<bool> IsInstallPathInUseAsync(
        string installPath,
        Guid? exceptGameId = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedPath = Path.GetFullPath(installPath);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM Games
                WHERE InstallPath = $path COLLATE NOCASE
                  AND ($exceptId IS NULL OR Id <> $exceptId)
            );
            """;
        command.Parameters.AddWithValue("$path", normalizedPath);
        command.Parameters.AddWithValue("$exceptId", exceptGameId?.ToString("D") is { } id
            ? id
            : DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    public async Task UpsertAsync(Game game, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentException.ThrowIfNullOrWhiteSpace(game.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(game.InstallPath);

        var normalizedPath = Path.GetFullPath(game.InstallPath);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var duplicateCommand = connection.CreateCommand())
        {
            duplicateCommand.Transaction = (SqliteTransaction)transaction;
            duplicateCommand.CommandText = """
                SELECT EXISTS (
                    SELECT 1 FROM Games
                    WHERE InstallPath = $path COLLATE NOCASE AND Id <> $id
                );
                """;
            duplicateCommand.Parameters.AddWithValue("$path", normalizedPath);
            duplicateCommand.Parameters.AddWithValue("$id", game.Id.ToString("D"));
            if (Convert.ToInt64(await duplicateCommand.ExecuteScalarAsync(cancellationToken)) != 0)
            {
                throw new InvalidOperationException("Gra z tej lokalizacji jest już w bibliotece.");
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO Games (Id, Name, InstallPath, Platform, IconPath, Version,
                                   ExecutablePath, SourceAppId, ProfileId, EngineName,
                                   EngineScore, EngineStatus, AddedAt)
                VALUES ($id, $name, $path, $platform, $iconPath, $version,
                        $executablePath, $sourceAppId, $profileId, $engineName,
                        $engineScore, $engineStatus, $addedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    Name = excluded.Name,
                    InstallPath = excluded.InstallPath,
                    Platform = excluded.Platform,
                    IconPath = excluded.IconPath,
                    Version = excluded.Version,
                    ExecutablePath = excluded.ExecutablePath,
                    SourceAppId = excluded.SourceAppId,
                    ProfileId = excluded.ProfileId,
                    EngineName = excluded.EngineName,
                    EngineScore = excluded.EngineScore,
                    EngineStatus = excluded.EngineStatus;
                """;
            command.Parameters.AddWithValue("$id", game.Id.ToString("D"));
            command.Parameters.AddWithValue("$name", game.Name.Trim());
            command.Parameters.AddWithValue("$path", normalizedPath);
            command.Parameters.AddWithValue("$platform", game.Platform);
            command.Parameters.AddWithValue("$iconPath", (object?)game.IconPath ?? DBNull.Value);
            command.Parameters.AddWithValue("$version", (object?)game.Version ?? DBNull.Value);
            command.Parameters.AddWithValue("$executablePath", (object?)game.ExecutablePath ?? DBNull.Value);
            command.Parameters.AddWithValue("$sourceAppId", (object?)game.SourceAppId ?? DBNull.Value);
            command.Parameters.AddWithValue("$profileId", (object?)game.ProfileId ?? DBNull.Value);
            command.Parameters.AddWithValue("$engineName", game.EngineName);
            command.Parameters.AddWithValue("$engineScore", game.EngineScore);
            command.Parameters.AddWithValue("$engineStatus", game.EngineStatus);
            command.Parameters.AddWithValue("$addedAt", game.AddedAt.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var invalidate = connection.CreateCommand())
        {
            invalidate.Transaction = (SqliteTransaction)transaction;
            invalidate.CommandText = """
                DELETE FROM ModDependencyCheckResults WHERE GameId = $gameId;
                DELETE FROM ModLoadOrderResults WHERE GameId = $gameId;
                DELETE FROM ModCompatibilityResults WHERE GameId = $gameId;
                """;
            invalidate.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
            await invalidate.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Games WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = ON;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
