using System.Globalization;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

public sealed class SqliteModUpdateRepository(AppDataPaths paths) : IModUpdateDetectionRepository
{
    private const string LaunchCountSetting = "ModUpdateReminderLaunchCount";

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public async Task BeginApplicationSessionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var launchCount = 0;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT Value FROM Settings WHERE Key = $key;";
            read.Parameters.AddWithValue("$key", LaunchCountSetting);
            var storedCount = await read.ExecuteScalarAsync(cancellationToken) as string;
            if (storedCount is not null
                && !int.TryParse(storedCount, NumberStyles.None, CultureInfo.InvariantCulture, out launchCount))
            {
                throw new InvalidDataException("Baza zawiera nieprawidłowy licznik uruchomień przypomnień UPDATE.");
            }
        }

        launchCount = checked(launchCount + 1);
        await using (var save = connection.CreateCommand())
        {
            save.Transaction = transaction;
            save.CommandText = """
                INSERT INTO Settings (Key, Value) VALUES ($key, $value)
                ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                """;
            save.Parameters.AddWithValue("$key", LaunchCountSetting);
            save.Parameters.AddWithValue("$value", launchCount.ToString(CultureInfo.InvariantCulture));
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var reminders = connection.CreateCommand())
        {
            reminders.Transaction = transaction;
            reminders.CommandText = """
                UPDATE ModUpdateNotifications
                SET IsRead = 0, UpdatedAt = $updatedAt
                WHERE IsActive = 1 AND IsRead = 1
                  AND $launchCount - LastDismissedLaunchCount >= 2;
                """;
            reminders.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            reminders.Parameters.AddWithValue("$launchCount", launchCount);
            await reminders.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<ModUpdateCheckResult?> GetAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT SourceSignature, InstalledVersion, Status, AvailableVersion, AvailableFileId,
                   AvailableAt, Changelog, UpdateUrl, GameCompatibility, LoaderCompatibility,
                   Diagnostic, LastAttemptAt, LastSuccessfulCheckAt
            FROM ModUpdateChecks
            WHERE GameId = $gameId AND ModId = $modId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadCheck(gameId, modId, reader)
            : null;
    }

    public async Task<IReadOnlyList<ModUpdateNotification>> GetActiveNotificationsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, GameId, ModId, SourceSignature, GameName, ModName, Author, Platform,
                   InstalledVersion, AvailableVersion, AvailableFileId, AvailableAt,
                   Changelog, UpdateUrl, Status, GameCompatibility, LoaderCompatibility,
                   Diagnostic, IsActive, IsRead, FirstSeenAt, UpdatedAt
            FROM ModUpdateNotifications
            WHERE IsActive = 1
            ORDER BY UpdatedAt DESC, FirstSeenAt DESC;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var notifications = new List<ModUpdateNotification>();
        while (await reader.ReadAsync(cancellationToken))
            notifications.Add(ReadNotification(reader));
        return notifications;
    }

    public async Task SaveAsync(
        ModUpdateCheckResult result,
        ModUpdateNotification? notification,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        string? existingSignature;
        await using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = """
                SELECT SourceSignature FROM ModUpdateChecks
                WHERE GameId = $gameId AND ModId = $modId;
                """;
            lookup.Parameters.AddWithValue("$gameId", result.GameId.ToString("D"));
            lookup.Parameters.AddWithValue("$modId", result.ModId.ToString("D"));
            existingSignature = await lookup.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (existingSignature is not null
            && !string.Equals(existingSignature, result.SourceSignature, StringComparison.Ordinal))
        {
            await DeactivateNotificationsAsync(
                connection,
                transaction,
                result.GameId,
                result.ModId,
                cancellationToken);
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO ModUpdateChecks (
                    GameId, ModId, SourceSignature, InstalledVersion, Status, AvailableVersion,
                    AvailableFileId, AvailableAt, Changelog, UpdateUrl, GameCompatibility,
                    LoaderCompatibility, Diagnostic, LastAttemptAt, LastSuccessfulCheckAt)
                VALUES (
                    $gameId, $modId, $sourceSignature, $installedVersion, $status, $availableVersion,
                    $availableFileId, $availableAt, $changelog, $updateUrl, $gameCompatibility,
                    $loaderCompatibility, $diagnostic, $lastAttemptAt, $lastSuccessfulCheckAt)
                ON CONFLICT(GameId, ModId) DO UPDATE SET
                    SourceSignature = excluded.SourceSignature,
                    InstalledVersion = excluded.InstalledVersion,
                    Status = excluded.Status,
                    AvailableVersion = excluded.AvailableVersion,
                    AvailableFileId = excluded.AvailableFileId,
                    AvailableAt = excluded.AvailableAt,
                    Changelog = excluded.Changelog,
                    UpdateUrl = excluded.UpdateUrl,
                    GameCompatibility = excluded.GameCompatibility,
                    LoaderCompatibility = excluded.LoaderCompatibility,
                    Diagnostic = excluded.Diagnostic,
                    LastAttemptAt = excluded.LastAttemptAt,
                    LastSuccessfulCheckAt = excluded.LastSuccessfulCheckAt;
                """;
            command.Parameters.AddWithValue("$gameId", result.GameId.ToString("D"));
            command.Parameters.AddWithValue("$modId", result.ModId.ToString("D"));
            command.Parameters.AddWithValue("$sourceSignature", result.SourceSignature);
            command.Parameters.AddWithValue("$installedVersion", DbValue(result.InstalledVersion));
            command.Parameters.AddWithValue("$status", result.Status.ToString());
            command.Parameters.AddWithValue("$availableVersion", DbValue(result.AvailableVersion));
            command.Parameters.AddWithValue("$availableFileId", DbValue(result.AvailableFileId));
            command.Parameters.AddWithValue("$availableAt", DbValue(result.AvailableAt));
            command.Parameters.AddWithValue("$changelog", DbValue(result.Changelog));
            command.Parameters.AddWithValue("$updateUrl", DbValue(result.UpdateUrl));
            command.Parameters.AddWithValue("$gameCompatibility", result.GameCompatibility.ToString());
            command.Parameters.AddWithValue("$loaderCompatibility", result.LoaderCompatibility.ToString());
            command.Parameters.AddWithValue("$diagnostic", DbValue(result.Diagnostic));
            command.Parameters.AddWithValue("$lastAttemptAt", result.LastAttemptAt.ToString("O"));
            command.Parameters.AddWithValue("$lastSuccessfulCheckAt", DbValue(result.LastSuccessfulCheckAt));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (result.Status == ModUpdateStatus.UpdateAvailable && notification is not null)
        {
            await DeactivateNotificationsAsync(
                connection,
                transaction,
                result.GameId,
                result.ModId,
                cancellationToken);
            await UpsertNotificationAsync(connection, transaction, notification, cancellationToken);
        }
        else if (result.Status == ModUpdateStatus.CheckFailed)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE ModUpdateNotifications
                SET Status = $status, Diagnostic = $diagnostic, UpdatedAt = $updatedAt
                WHERE GameId = $gameId AND ModId = $modId
                  AND SourceSignature = $sourceSignature AND IsActive = 1;
                """;
            command.Parameters.AddWithValue("$status", ModUpdateStatus.CheckFailed.ToString());
            command.Parameters.AddWithValue("$diagnostic", DbValue(result.Diagnostic));
            command.Parameters.AddWithValue("$updatedAt", result.LastAttemptAt.ToString("O"));
            command.Parameters.AddWithValue("$gameId", result.GameId.ToString("D"));
            command.Parameters.AddWithValue("$modId", result.ModId.ToString("D"));
            command.Parameters.AddWithValue("$sourceSignature", result.SourceSignature);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            await DeactivateNotificationsAsync(
                connection,
                transaction,
                result.GameId,
                result.ModId,
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> MarkNotificationReadAsync(
        string notificationId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ModUpdateNotifications
            SET IsRead = 1,
                LastDismissedLaunchCount = COALESCE((
                    SELECT CAST(Value AS INTEGER) FROM Settings WHERE Key = $launchCountKey
                ), 0),
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$launchCountKey", LaunchCountSetting);
        command.Parameters.AddWithValue("$id", notificationId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task InvalidateAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM ModUpdateChecks
                WHERE GameId = $gameId AND ModId = $modId;
                """;
            command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            command.Parameters.AddWithValue("$modId", modId.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await DeactivateNotificationsAsync(connection, transaction, gameId, modId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task UpsertNotificationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ModUpdateNotification notification,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModUpdateNotifications (
                Id, GameId, ModId, SourceSignature, GameName, ModName, Author, Platform,
                InstalledVersion, AvailableVersion, AvailableFileId, AvailableAt,
                Changelog, UpdateUrl, Status, GameCompatibility, LoaderCompatibility,
                Diagnostic, IsActive, IsRead, FirstSeenAt, UpdatedAt)
            VALUES (
                $id, $gameId, $modId, $sourceSignature, $gameName, $modName, $author, $platform,
                $installedVersion, $availableVersion, $availableFileId, $availableAt,
                $changelog, $updateUrl, $status, $gameCompatibility, $loaderCompatibility,
                $diagnostic, 1, 0, $firstSeenAt, $updatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                SourceSignature = excluded.SourceSignature,
                GameName = excluded.GameName,
                ModName = excluded.ModName,
                Author = excluded.Author,
                Platform = excluded.Platform,
                InstalledVersion = excluded.InstalledVersion,
                AvailableVersion = excluded.AvailableVersion,
                AvailableFileId = excluded.AvailableFileId,
                AvailableAt = excluded.AvailableAt,
                Changelog = excluded.Changelog,
                UpdateUrl = excluded.UpdateUrl,
                Status = excluded.Status,
                GameCompatibility = excluded.GameCompatibility,
                LoaderCompatibility = excluded.LoaderCompatibility,
                Diagnostic = excluded.Diagnostic,
                IsActive = 1,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$id", notification.Id);
        command.Parameters.AddWithValue("$gameId", notification.GameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", notification.ModId.ToString("D"));
        command.Parameters.AddWithValue("$sourceSignature", notification.SourceSignature);
        command.Parameters.AddWithValue("$gameName", notification.GameName);
        command.Parameters.AddWithValue("$modName", notification.ModName);
        command.Parameters.AddWithValue("$author", DbValue(notification.Author));
        command.Parameters.AddWithValue("$platform", notification.Platform.ToString());
        command.Parameters.AddWithValue("$installedVersion", notification.InstalledVersion);
        command.Parameters.AddWithValue("$availableVersion", notification.AvailableVersion);
        command.Parameters.AddWithValue("$availableFileId", DbValue(notification.AvailableFileId));
        command.Parameters.AddWithValue("$availableAt", DbValue(notification.AvailableAt));
        command.Parameters.AddWithValue("$changelog", DbValue(notification.Changelog));
        command.Parameters.AddWithValue("$updateUrl", DbValue(notification.UpdateUrl));
        command.Parameters.AddWithValue("$status", notification.Status.ToString());
        command.Parameters.AddWithValue("$gameCompatibility", notification.GameCompatibility.ToString());
        command.Parameters.AddWithValue("$loaderCompatibility", notification.LoaderCompatibility.ToString());
        command.Parameters.AddWithValue("$diagnostic", DbValue(notification.Diagnostic));
        command.Parameters.AddWithValue("$firstSeenAt", notification.FirstSeenAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", notification.UpdatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DeactivateNotificationsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE ModUpdateNotifications
            SET IsActive = 0, UpdatedAt = $updatedAt
            WHERE GameId = $gameId AND ModId = $modId AND IsActive = 1;
            """;
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static ModUpdateCheckResult ReadCheck(
        Guid gameId,
        Guid modId,
        SqliteDataReader reader)
    {
        if (!Enum.TryParse<ModUpdateStatus>(reader.GetString(2), out var status)
            || !Enum.TryParse<ModUpdateCompatibility>(reader.GetString(8), out var gameCompatibility)
            || !Enum.TryParse<ModUpdateCompatibility>(reader.GetString(9), out var loaderCompatibility))
        {
            throw new InvalidDataException("Baza zawiera nieznany stan weryfikacji aktualizacji moda.");
        }

        return new ModUpdateCheckResult
        {
            GameId = gameId,
            ModId = modId,
            SourceSignature = reader.GetString(0),
            InstalledVersion = ReadNullableString(reader, 1),
            Status = status,
            AvailableVersion = ReadNullableString(reader, 3),
            AvailableFileId = ReadNullableString(reader, 4),
            AvailableAt = ReadNullableDate(reader, 5),
            Changelog = ReadNullableString(reader, 6),
            UpdateUrl = ReadNullableString(reader, 7),
            GameCompatibility = gameCompatibility,
            LoaderCompatibility = loaderCompatibility,
            Diagnostic = ReadNullableString(reader, 10),
            LastAttemptAt = ReadDate(reader, 11),
            LastSuccessfulCheckAt = ReadNullableDate(reader, 12)
        };
    }

    private static ModUpdateNotification ReadNotification(SqliteDataReader reader)
    {
        if (!Guid.TryParse(reader.GetString(1), out var gameId)
            || !Guid.TryParse(reader.GetString(2), out var modId)
            || !Enum.TryParse<ConnectPlatform>(reader.GetString(7), out var platform)
            || !Enum.TryParse<ModUpdateStatus>(reader.GetString(14), out var status)
            || !Enum.TryParse<ModUpdateCompatibility>(reader.GetString(15), out var gameCompatibility)
            || !Enum.TryParse<ModUpdateCompatibility>(reader.GetString(16), out var loaderCompatibility))
        {
            throw new InvalidDataException("Baza zawiera nieprawidłowe dane powiadomienia o aktualizacji.");
        }

        return new ModUpdateNotification
        {
            Id = reader.GetString(0),
            GameId = gameId,
            ModId = modId,
            SourceSignature = reader.GetString(3),
            GameName = reader.GetString(4),
            ModName = reader.GetString(5),
            Author = ReadNullableString(reader, 6),
            Platform = platform,
            InstalledVersion = reader.GetString(8),
            AvailableVersion = reader.GetString(9),
            AvailableFileId = ReadNullableString(reader, 10),
            AvailableAt = ReadNullableDate(reader, 11),
            Changelog = ReadNullableString(reader, 12),
            UpdateUrl = ReadNullableString(reader, 13),
            Status = status,
            GameCompatibility = gameCompatibility,
            LoaderCompatibility = loaderCompatibility,
            Diagnostic = ReadNullableString(reader, 17),
            IsActive = reader.GetInt64(18) != 0,
            IsRead = reader.GetInt64(19) != 0,
            FirstSeenAt = ReadDate(reader, 20),
            UpdatedAt = ReadDate(reader, 21)
        };
    }

    private static object DbValue(string? value) => (object?)value ?? DBNull.Value;
    private static object DbValue(DateTimeOffset? value) =>
        value is null ? DBNull.Value : value.Value.ToString("O");

    private static string? ReadNullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? ReadNullableDate(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ReadDate(reader, ordinal);

    private static DateTimeOffset ReadDate(SqliteDataReader reader, int ordinal) =>
        DateTimeOffset.Parse(
            reader.GetString(ordinal),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }
}
