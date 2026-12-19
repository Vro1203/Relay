using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Database;

internal static class SqliteConnectSourceStore
{
    private sealed record GameEvidence(IReadOnlyList<string> Names, bool IsComplete);
    public static async Task SyncFromModAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Mod mod,
        CancellationToken cancellationToken)
    {
        var currentStatus = await GetStatusAsync(
            connection,
            transaction,
            mod.Id,
            cancellationToken);
        if (currentStatus == ConnectSourceStatus.Manual)
        {
            await UpdateInstalledVersionAsync(connection, transaction, mod, cancellationToken);
            return;
        }
        if (currentStatus == ConnectSourceStatus.Confirmed
            && await HasOnlineVerificationAsync(connection, transaction, mod.Id, cancellationToken))
        {
            await UpdateInstalledVersionAsync(connection, transaction, mod, cancellationToken);
            return;
        }

        await UpsertAsync(
            connection,
            transaction,
            ConnectSourceFactory.FromMod(mod),
            cancellationToken);
    }

    public static async Task BackfillMissingAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var legacyMods = new List<Mod>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT m.Id, m.GameId, m.Name, m.Version, m.IdentityJson
                FROM Mods m
                LEFT JOIN ModConnectSources s ON s.ModId = m.Id
                WHERE s.ModId IS NULL
                ORDER BY m.Id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                legacyMods.Add(new Mod
                {
                    Id = Guid.Parse(reader.GetString(0)),
                    GameId = Guid.Parse(reader.GetString(1)),
                    Name = reader.GetString(2),
                    Version = reader.IsDBNull(3) ? null : reader.GetString(3),
                    Identity = reader.IsDBNull(4)
                        ? null
                        : JsonSerializer.Deserialize<ModIdentity>(reader.GetString(4))
                            ?? throw new JsonException("Nie można odczytać istniejącej tożsamości moda.")
                });
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var mod in legacyMods)
        {
            var source = ConnectSourceFactory.FromMod(mod);
            await UpsertAsync(connection, transaction, source, cancellationToken, ignoreExisting: true);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public static async Task<ModConnectSource?> GetAsync(
        SqliteConnection connection,
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT GameId, ModId, Platform, PlatformGameId, PlatformModId, PackageId,
                   Name, Author, InstalledVersion, ModPageUrl, DownloadedFileId,
                   Description, LastUpdatedAt, LatestChangelog, FilesJson,
                   AvailableVersionsJson, DependenciesJson,
                   RecognitionMethod, Status, EvidenceJson, LastVerifiedAt
            FROM ModConnectSources
            WHERE GameId = $gameId AND ModId = $modId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadSource(reader)
            : null;
    }

    public static async Task<IReadOnlyList<ModConnectSource>> GetByGameAsync(
        SqliteConnection connection,
        Guid gameId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT GameId, ModId, Platform, PlatformGameId, PlatformModId, PackageId,
                   Name, Author, InstalledVersion, ModPageUrl, DownloadedFileId,
                   Description, LastUpdatedAt, LatestChangelog, FilesJson,
                   AvailableVersionsJson, DependenciesJson,
                   RecognitionMethod, Status, EvidenceJson, LastVerifiedAt
            FROM ModConnectSources
            WHERE GameId = $gameId
            ORDER BY ModId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var sources = new List<ModConnectSource>();
        while (await reader.ReadAsync(cancellationToken))
            sources.Add(ReadSource(reader));
        return sources;
    }

    public static async Task SetManualAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ModConnectSource source,
        CancellationToken cancellationToken)
    {
        await using var lookup = connection.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = "SELECT GameId FROM Mods WHERE Id = $modId;";
        lookup.Parameters.AddWithValue("$modId", source.ModId.ToString("D"));
        var gameId = await lookup.ExecuteScalarAsync(cancellationToken) as string;
        if (gameId is null)
            throw new KeyNotFoundException($"Nie znaleziono moda CONNECT {source.ModId}.");
        if (!Guid.TryParse(gameId, out var actualGameId) || actualGameId != source.GameId)
            throw new InvalidOperationException("Mod CONNECT nie należy do wskazanej gry.");

        await UpsertAsync(
            connection,
            transaction,
            source with
            {
                RecognitionMethod = ConnectRecognitionMethod.Manual,
                LastVerifiedAt = null
            },
            cancellationToken);
    }

    public static async Task<bool> SaveVerifiedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ModConnectSource source,
        CancellationToken cancellationToken)
    {
        if (source.Platform == ConnectPlatform.Unknown
            || source.Status != ConnectSourceStatus.Confirmed
            || source.RecognitionMethod != ConnectRecognitionMethod.PlatformApi
            || source.LastVerifiedAt is null
            || string.IsNullOrWhiteSpace(source.PlatformGameId)
            || string.IsNullOrWhiteSpace(source.PlatformModId))
        {
            throw new ArgumentException("Zweryfikowane źródło CONNECT musi zawierać identyfikatory platformy i datę weryfikacji.", nameof(source));
        }

        await using var lookup = connection.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = """
            SELECT m.GameId, s.Status, s.Platform, s.PlatformGameId, s.PlatformModId, s.PackageId
            FROM Mods m
            LEFT JOIN ModConnectSources s ON s.ModId = m.Id
            WHERE m.Id = $modId;
            """;
        lookup.Parameters.AddWithValue("$modId", source.ModId.ToString("D"));
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new KeyNotFoundException($"Nie znaleziono moda CONNECT {source.ModId}.");
        if (!Guid.TryParse(reader.GetString(0), out var actualGameId) || actualGameId != source.GameId)
            throw new InvalidOperationException("Mod CONNECT nie należy do wskazanej gry.");
        if (!reader.IsDBNull(1))
        {
            if (!Enum.TryParse<ConnectSourceStatus>(reader.GetString(1), out var currentStatus))
                throw new InvalidDataException($"Nieznany stan źródła CONNECT: {reader.GetString(1)}.");
            if (currentStatus == ConnectSourceStatus.Manual)
                return false;
            if (currentStatus == ConnectSourceStatus.Confirmed)
            {
                var existingPlatform = reader.GetString(2);
                var existingGameId = reader.IsDBNull(3) ? null : reader.GetString(3);
                var existingModId = reader.IsDBNull(4) ? null : reader.GetString(4);
                var existingPackageId = reader.IsDBNull(5) ? null : reader.GetString(5);
                var sameSource = string.Equals(
                        existingPlatform,
                        source.Platform.ToString(),
                        StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existingGameId, source.PlatformGameId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existingModId, source.PlatformModId, StringComparison.OrdinalIgnoreCase)
                    && (existingPackageId is null
                        || source.PackageId is null
                        || string.Equals(existingPackageId, source.PackageId, StringComparison.OrdinalIgnoreCase));
                if (!sameSource)
                    return false;
            }
        }
        await reader.DisposeAsync();

        await UpsertAsync(connection, transaction, source, cancellationToken);
        return true;
    }

    private static async Task<ConnectSourceStatus?> GetStatusAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid modId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Status FROM ModConnectSources WHERE ModId = $modId;";
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (value is null)
            return null;
        if (!Enum.TryParse<ConnectSourceStatus>(value, out var status))
            throw new InvalidDataException($"Nieznany stan źródła CONNECT: {value}.");
        return status;
    }

    private static async Task UpsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ModConnectSource source,
        CancellationToken cancellationToken,
        bool ignoreExisting = false)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ignoreExisting
            ? """
                INSERT OR IGNORE INTO ModConnectSources
                    (ModId, GameId, Platform, PlatformGameId, PlatformModId, PackageId,
                     Name, Author, InstalledVersion, ModPageUrl, DownloadedFileId,
                     Description, LastUpdatedAt, LatestChangelog, FilesJson,
                     AvailableVersionsJson, DependenciesJson,
                     RecognitionMethod, Status, EvidenceJson, LastVerifiedAt)
                VALUES
                    ($modId, $gameId, $platform, $platformGameId, $platformModId, $packageId,
                     $name, $author, $installedVersion, $modPageUrl, $downloadedFileId,
                     $description, $lastUpdatedAt, $latestChangelog, $filesJson,
                     $availableVersionsJson, $dependenciesJson,
                     $recognitionMethod, $status, $evidenceJson, $lastVerifiedAt);
                """
            : """
                INSERT INTO ModConnectSources
                    (ModId, GameId, Platform, PlatformGameId, PlatformModId, PackageId,
                     Name, Author, InstalledVersion, ModPageUrl, DownloadedFileId,
                     Description, LastUpdatedAt, LatestChangelog, FilesJson,
                     AvailableVersionsJson, DependenciesJson,
                     RecognitionMethod, Status, EvidenceJson, LastVerifiedAt)
                VALUES
                    ($modId, $gameId, $platform, $platformGameId, $platformModId, $packageId,
                     $name, $author, $installedVersion, $modPageUrl, $downloadedFileId,
                     $description, $lastUpdatedAt, $latestChangelog, $filesJson,
                     $availableVersionsJson, $dependenciesJson,
                     $recognitionMethod, $status, $evidenceJson, $lastVerifiedAt)
                ON CONFLICT(ModId) DO UPDATE SET
                    GameId = excluded.GameId,
                    Platform = excluded.Platform,
                    PlatformGameId = excluded.PlatformGameId,
                    PlatformModId = excluded.PlatformModId,
                    PackageId = excluded.PackageId,
                    Name = excluded.Name,
                    Author = excluded.Author,
                    InstalledVersion = excluded.InstalledVersion,
                    ModPageUrl = excluded.ModPageUrl,
                    DownloadedFileId = excluded.DownloadedFileId,
                    Description = excluded.Description,
                    LastUpdatedAt = excluded.LastUpdatedAt,
                    LatestChangelog = excluded.LatestChangelog,
                    FilesJson = excluded.FilesJson,
                    AvailableVersionsJson = excluded.AvailableVersionsJson,
                    DependenciesJson = excluded.DependenciesJson,
                    RecognitionMethod = excluded.RecognitionMethod,
                    Status = excluded.Status,
                    EvidenceJson = excluded.EvidenceJson,
                    LastVerifiedAt = excluded.LastVerifiedAt;
                """;
        command.Parameters.AddWithValue("$modId", source.ModId.ToString("D"));
        command.Parameters.AddWithValue("$gameId", source.GameId.ToString("D"));
        command.Parameters.AddWithValue("$platform", source.Platform.ToString());
        command.Parameters.AddWithValue("$platformGameId", (object?)source.PlatformGameId ?? DBNull.Value);
        command.Parameters.AddWithValue("$platformModId", (object?)source.PlatformModId ?? DBNull.Value);
        command.Parameters.AddWithValue("$packageId", (object?)source.PackageId ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", (object?)source.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("$author", (object?)source.Author ?? DBNull.Value);
        command.Parameters.AddWithValue("$installedVersion", (object?)source.InstalledVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$modPageUrl", (object?)source.ModPageUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$downloadedFileId", (object?)source.DownloadedFileId ?? DBNull.Value);
        command.Parameters.AddWithValue("$description", (object?)source.Description ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$lastUpdatedAt",
            source.LastUpdatedAt?.ToString("O") is { } updatedAt ? updatedAt : DBNull.Value);
        command.Parameters.AddWithValue("$latestChangelog", (object?)source.LatestChangelog ?? DBNull.Value);
        command.Parameters.AddWithValue("$filesJson", JsonSerializer.Serialize(source.Files));
        command.Parameters.AddWithValue("$availableVersionsJson", JsonSerializer.Serialize(source.AvailableVersions));
        command.Parameters.AddWithValue("$dependenciesJson", JsonSerializer.Serialize(source.Dependencies));
        command.Parameters.AddWithValue("$recognitionMethod", source.RecognitionMethod.ToString());
        command.Parameters.AddWithValue("$status", source.Status.ToString());
        var evidence = source.Evidence.Where(item => item.Kind != "ConnectGameEvidence").ToList();
        if (source.SupportedGameNames.Count > 0)
            evidence.Add(new ConnectSourceEvidence
            {
                Kind = "ConnectGameEvidence",
                Value = JsonSerializer.Serialize(new GameEvidence(source.SupportedGameNames, source.HasCompleteGameEvidence)),
                Confidence = source.HasCompleteGameEvidence
                    ? ModIdentityConfidence.Confirmed : ModIdentityConfidence.Unknown
            });
        command.Parameters.AddWithValue("$evidenceJson", JsonSerializer.Serialize(evidence));
        command.Parameters.AddWithValue(
            "$lastVerifiedAt",
            source.LastVerifiedAt?.ToString("O") is { } verifiedAt ? verifiedAt : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static ModConnectSource ReadSource(SqliteDataReader reader)
    {
        if (!Enum.TryParse<ConnectPlatform>(reader.GetString(2), out var platform)
            || !Enum.TryParse<ConnectRecognitionMethod>(reader.GetString(17), out var recognitionMethod)
            || !Enum.TryParse<ConnectSourceStatus>(reader.GetString(18), out var status))
        {
            throw new InvalidDataException("Nieznana wartość modelu źródła CONNECT w bazie.");
        }

        var evidence = DeserializeList<ConnectSourceEvidence>(reader.GetString(19));
        var gameEvidence = evidence.FirstOrDefault(item => item.Kind == "ConnectGameEvidence") is { } stored
            ? JsonSerializer.Deserialize<GameEvidence>(stored.Value)
                ?? throw new JsonException("Nie można odczytać potwierdzenia gry CONNECT.")
            : null;
        return new ModConnectSource
        {
            GameId = Guid.Parse(reader.GetString(0)),
            ModId = Guid.Parse(reader.GetString(1)),
            Platform = platform,
            PlatformGameId = reader.IsDBNull(3) ? null : reader.GetString(3),
            PlatformModId = reader.IsDBNull(4) ? null : reader.GetString(4),
            PackageId = reader.IsDBNull(5) ? null : reader.GetString(5),
            Name = reader.IsDBNull(6) ? null : reader.GetString(6),
            Author = reader.IsDBNull(7) ? null : reader.GetString(7),
            InstalledVersion = reader.IsDBNull(8) ? null : reader.GetString(8),
            ModPageUrl = reader.IsDBNull(9) ? null : reader.GetString(9),
            DownloadedFileId = reader.IsDBNull(10) ? null : reader.GetString(10),
            Description = reader.IsDBNull(11) ? null : reader.GetString(11),
            LastUpdatedAt = reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12)),
            LatestChangelog = reader.IsDBNull(13) ? null : reader.GetString(13),
            Files = DeserializeList<ConnectRemoteFile>(reader.GetString(14)),
            AvailableVersions = DeserializeList<ConnectRemoteVersion>(reader.GetString(15)),
            Dependencies = DeserializeList<string>(reader.GetString(16)),
            RecognitionMethod = recognitionMethod,
            Status = status,
            Evidence = evidence,
            SupportedGameNames = gameEvidence?.Names ?? [],
            HasCompleteGameEvidence = gameEvidence?.IsComplete == true,
            LastVerifiedAt = reader.IsDBNull(20)
                ? null
                : DateTimeOffset.Parse(reader.GetString(20))
        };
    }

    private static async Task<bool> HasOnlineVerificationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid modId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT LastVerifiedAt IS NOT NULL FROM ModConnectSources WHERE ModId = $modId;";
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private static async Task UpdateInstalledVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Mod mod,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE ModConnectSources
            SET InstalledVersion = $version
            WHERE ModId = $modId;
            """;
        update.Parameters.AddWithValue("$version", (object?)VersionOf(mod) ?? DBNull.Value);
        update.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IReadOnlyList<T> DeserializeList<T>(string json) =>
        JsonSerializer.Deserialize<IReadOnlyList<T>>(json)
        ?? throw new JsonException($"Nie można odczytać danych CONNECT typu {typeof(T).Name}.");

    private static string? VersionOf(Mod mod) => mod.Version ?? mod.Identity?.Version;
}
