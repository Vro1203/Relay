using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class DependencyNotificationService(
    AppDataPaths paths,
    IGameRepository games,
    IModRepository mods,
    IModLibraryService library,
    IModDependencyCheckService checks,
    ISafeScanService safeScans,
    IRunningGameDetector runningGames,
    IGameOperationState operations,
    IOperationLogger logger,
    IModLoadOrderService? loadOrders = null) : IDependencyNotificationService
{
    private sealed record Payload(
        string GameName,
        string ModName,
        DependencyNotificationSeverity Severity,
        ModDependencyCheckResult? Result,
        ModLoadOrderIssue? LoadOrderIssue = null)
    {
        public string Category { get; init; } =
            LoadOrderIssue is null ? "Dependency" : "LoadOrder";
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWrite
    }.ToString();

    public async Task<IReadOnlyList<DependencyNotification>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, GameId, ModId, PayloadJson, IsActive, IsRead, FirstSeenAt, UpdatedAt
            FROM DependencyNotifications ORDER BY UpdatedAt DESC, Id;
            """;
        var notifications = new List<DependencyNotification>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var payload = JsonSerializer.Deserialize<Payload>(reader.GetString(3), JsonOptions)
                ?? throw new JsonException("Nie można odczytać powiadomienia zależności.");
            notifications.Add(new DependencyNotification
            {
                Id = reader.GetString(0),
                GameId = Guid.Parse(reader.GetString(1)),
                ModId = Guid.Parse(reader.GetString(2)),
                GameName = payload.GameName,
                ModName = payload.ModName,
                Severity = payload.Severity,
                Result = payload.Result,
                LoadOrderIssue = payload.LoadOrderIssue,
                IsActive = reader.GetBoolean(4),
                IsRead = reader.GetBoolean(5),
                FirstSeenAt = DateTimeOffset.Parse(reader.GetString(6)),
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(7))
            });
        }
        return notifications;
    }

    public async Task<IReadOnlyList<DependencyNotification>> SynchronizeAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gameMods);
        ArgumentNullException.ThrowIfNull(records);
        if (gameMods.Any(mod => mod.GameId != game.Id)
            || records.Any(record => record.GameId != game.Id)
            || !gameMods.Select(mod => mod.Id).Order().SequenceEqual(records.Select(record => record.SourceModId).Order()))
            throw new ArgumentException("Powiadomienia wymagają pełnych wyników CHECK dla modów jednej gry.");

        var modsById = gameMods.ToDictionary(mod => mod.Id);
        var incomplete = records
            .Where(record =>
            {
                var mod = modsById[record.SourceModId];
                var analysisStatus = mod.Identity?.DependencyAnalysis.Status;
                return analysisStatus is null
                    || !analysisStatus.Value.IsConclusive()
                    || record.Results.Any(result =>
                        result.Status is ModDependencyCheckStatus.Unknown or ModDependencyCheckStatus.Ambiguous
                        || !result.AnalysisStatus.IsConclusive());
            })
            .Select(record => record.SourceModId)
            .ToHashSet();
        var findings = new Dictionary<string, Payload>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            var mod = modsById[record.SourceModId];
            if (!mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var result in record.Results.Where(ShouldNotify))
            {
                var payload = new Payload(game.Name, mod.Name, Classify(result), result);
                findings.TryAdd(CreateId(result), payload);
            }
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var snapshots = records.Select(record => record.Snapshot)
            .Where(snapshot => !string.IsNullOrEmpty(snapshot))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (snapshots.Length > 1 || records.Any(record => string.IsNullOrEmpty(record.Snapshot))
            || (snapshots.Length == 1 && records.Any(record => record.Snapshot != snapshots[0])))
            throw new InvalidOperationException("Wyniki zależności pochodzą z różnych stanów danych.");
        var current = await ModDependencyCheckService.CaptureSnapshotAsync(
            connection, transaction, game, gameMods, cancellationToken);
        if (snapshots.Length == 1 && !string.Equals(snapshots[0], current, StringComparison.Ordinal))
            throw new InvalidOperationException("Dane zmieniły się przed aktualizacją powiadomień zależności.");
        foreach (var (id, payload) in findings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var signature = CreateSignature(payload);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO DependencyNotifications
                    (Id, GameId, ModId, PayloadJson, Signature, IsActive, IsRead, FirstSeenAt, UpdatedAt)
                VALUES ($id, $game, $mod, $payload, $signature, 1, 0, $now, $now)
                ON CONFLICT(Id) DO UPDATE SET
                    PayloadJson = excluded.PayloadJson,
                    IsRead = CASE WHEN IsActive = 0 OR Signature <> excluded.Signature THEN 0 ELSE IsRead END,
                    UpdatedAt = CASE WHEN IsActive = 0 OR Signature <> excluded.Signature
                                     THEN excluded.UpdatedAt ELSE UpdatedAt END,
                    Signature = excluded.Signature,
                    IsActive = 1;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                command.Parameters.AddWithValue(
                    "$mod",
                    (payload.Result
                        ?? throw new InvalidOperationException("Powiadomienie zależności nie ma wyniku CHECK."))
                    .RootModId.ToString("D"));
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(payload, JsonOptions));
            command.Parameters.AddWithValue("$signature", signature);
            command.Parameters.AddWithValue("$now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var existing = new List<(string Id, Guid ModId, Payload Payload)>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT Id, ModId, PayloadJson
                FROM DependencyNotifications
                WHERE GameId = $game AND IsActive = 1;
                """;
            command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var payload = JsonSerializer.Deserialize<Payload>(reader.GetString(2), JsonOptions)
                    ?? throw new JsonException("Nie można odczytać powiadomienia zależności.");
                existing.Add((reader.GetString(0), Guid.Parse(reader.GetString(1)), payload));
            }
        }
        foreach (var (id, modId, payload) in existing)
        {
            if (payload.Category == "LoadOrder")
                continue;
            if (findings.ContainsKey(id) || incomplete.Contains(modId)
                || (modsById.TryGetValue(modId, out var mod)
                    && !mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)))
                continue;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE DependencyNotifications SET IsActive = 0, IsRead = 0, UpdatedAt = $now WHERE Id = $id;
                """;
            command.Parameters.AddWithValue("$now", now);
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        await SynchronizeLoadOrderNotificationsAsync(game, gameMods, cancellationToken);
        return await GetAllAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DependencyNotification>> SynchronizeLoadOrderAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gameMods);
        if (gameMods.Any(mod => mod.GameId != game.Id))
            throw new ArgumentException("Powiadomienia kolejności muszą dotyczyć jednej gry.", nameof(gameMods));
        await SynchronizeLoadOrderNotificationsAsync(game, gameMods, cancellationToken);
        return await GetAllAsync(cancellationToken);
    }

    public async Task<bool> AcknowledgeAsync(
        string id,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DependencyNotifications SET IsRead = 1 WHERE Id = $id AND UpdatedAt = $updatedAt;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$updatedAt", updatedAt.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task SynchronizeLoadOrderNotificationsAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        CancellationToken cancellationToken)
    {
        if (loadOrders is null)
            return;

        var record = await loadOrders.GetAsync(game.Id, cancellationToken);
        var modsById = gameMods.ToDictionary(mod => mod.Id);
        var activeIds = gameMods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .Select(mod => mod.Id)
            .ToHashSet();
        var findings = new Dictionary<string, (Guid ModId, Payload Payload)>(StringComparer.Ordinal);
        if (record is null)
            return;
        if (record.GameId != game.Id)
            throw new InvalidDataException("Wynik kolejności ładowania wskazuje inną grę.");
        var uncertainModIds = record.Issues
            .Where(issue => issue.Kind == ModLoadOrderIssueKind.CannotDetermine)
            .SelectMany(issue => issue.ModIds)
            .ToHashSet();
        foreach (var issue in record.Issues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (issue.Kind == ModLoadOrderIssueKind.CannotDetermine)
                continue;
            var relatedIds = issue.ModIds
                .Where(modsById.ContainsKey)
                .Distinct()
                .Order()
                .ToArray();
            var primaryId = relatedIds.FirstOrDefault(activeIds.Contains);
            if (primaryId == Guid.Empty)
                continue;
            var relatedIssue = issue with
            {
                ModIds = relatedIds,
                ModNames = relatedIds.Select(id => modsById[id].Name).ToArray()
            };
            var payload = new Payload(
                game.Name,
                modsById[primaryId].Name,
                DependencyNotificationSeverity.High,
                null,
                relatedIssue);
            findings.TryAdd($"load-order:{game.Id:D}:{issue.Id}", (primaryId, payload));
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
            cancellationToken);
        var current = await ModDependencyCheckService.CaptureSnapshotAsync(
            connection,
            transaction,
            game,
            gameMods,
            cancellationToken);
        if (!string.Equals(record.Snapshot, current, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Dane gry lub modów zmieniły się przed zapisaniem powiadomień kolejności ładowania.");
        }

        foreach (var (id, finding) in findings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var signature = CreateSignature(finding.Payload);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO DependencyNotifications
                    (Id, GameId, ModId, PayloadJson, Signature, IsActive, IsRead, FirstSeenAt, UpdatedAt)
                VALUES ($id, $game, $mod, $payload, $signature, 1, 0, $now, $now)
                ON CONFLICT(Id) DO UPDATE SET
                    PayloadJson = excluded.PayloadJson,
                    IsRead = CASE WHEN IsActive = 0 OR Signature <> excluded.Signature THEN 0 ELSE IsRead END,
                    UpdatedAt = CASE WHEN IsActive = 0 OR Signature <> excluded.Signature
                                     THEN excluded.UpdatedAt ELSE UpdatedAt END,
                    Signature = excluded.Signature,
                    IsActive = 1;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
            command.Parameters.AddWithValue("$mod", finding.ModId.ToString("D"));
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(finding.Payload, JsonOptions));
            command.Parameters.AddWithValue("$signature", signature);
            command.Parameters.AddWithValue("$now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var existing = new List<(string Id, Payload Payload)>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT Id, PayloadJson
                FROM DependencyNotifications
                WHERE GameId = $game AND IsActive = 1;
                """;
            command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var payload = JsonSerializer.Deserialize<Payload>(reader.GetString(1), JsonOptions)
                    ?? throw new JsonException("Nie można odczytać powiadomienia zależności.");
                if (payload.Category == "LoadOrder")
                    existing.Add((reader.GetString(0), payload));
            }
        }
        foreach (var (id, payload) in existing)
        {
            if (findings.ContainsKey(id))
                continue;
            if (payload.LoadOrderIssue?.ModIds.Any(modId => activeIds.Contains(modId)
                && (record.Status is ModLoadOrderStatus.Undetermined or ModLoadOrderStatus.Unsupported
                    || uncertainModIds.Contains(modId))) == true)
                continue;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE DependencyNotifications
                SET IsActive = 0, IsRead = 0, UpdatedAt = $now
                WHERE Id = $id;
                """;
            command.Parameters.AddWithValue("$now", now);
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<string> CaptureSnapshotAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var snapshot = await ModDependencyCheckService.CaptureSnapshotAsync(
            connection,
            transaction,
            game,
            gameMods,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return snapshot;
    }

    public async Task<IReadOnlyList<DependencyNotification>> RefreshBackgroundAsync(
        CancellationToken cancellationToken = default)
    {
        var failures = new List<Exception>();
        foreach (var game in await games.GetAllAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!operations.TryGetVerificationVersion(game.Id, out var version))
                continue;
            try
            {
                if (await runningGames.IsRunningAsync(game, cancellationToken)
                    || await safeScans.HasPendingRecoveryAsync(game.Id, cancellationToken)
                    || !operations.IsVerificationVersionCurrent(game.Id, version))
                    continue;

                var gameMods = await mods.GetByGameAsync(game.Id, cancellationToken);
                var stale = gameMods.Where(mod => !library.IsIdentityCurrent(mod)).Select(mod => mod.Id).ToHashSet();
                var deployment = await library.VerifyDeploymentStateAsync(game, gameMods, cancellationToken);
                var records = await checks.EvaluateAsync(game, gameMods, deployment, stale, cancellationToken);
                if (operations.IsVerificationVersionCurrent(game.Id, version))
                    await SynchronizeAsync(game, gameMods, records, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                await logger.WriteAsync("ERROR", $"Background dependency notification verification failed for game {game.Id}: {exception}", cancellationToken);
                failures.Add(new InvalidOperationException($"Weryfikacja zależności gry {game.Name} nie powiodła się.", exception));
            }
        }
        if (failures.Count > 0)
            throw new AggregateException("Nie udało się zweryfikować zależności niektórych gier.", failures);
        return await GetAllAsync(cancellationToken);
    }

    private static bool ShouldNotify(ModDependencyCheckResult result) =>
        (result.Kind == ModDependencyKind.Analysis
            && result.IsProblem
            && result.AnalysisStatus is (ModDependencyAnalysisStatus.ManifestNotFound
                or ModDependencyAnalysisStatus.Failed
                or ModDependencyAnalysisStatus.AnalysisFailed
                or ModDependencyAnalysisStatus.Partial
                or ModDependencyAnalysisStatus.Ambiguous))
        || (result.AnalysisStatus.IsConclusive()
            && result.Confidence == ModIdentityConfidence.Confirmed
            && (result.Status == ModDependencyCheckStatus.OptionalMissing
                || (result.IsProblem
                    && result.Status is (ModDependencyCheckStatus.Missing
                        or ModDependencyCheckStatus.Disabled
                        or ModDependencyCheckStatus.VersionMismatch
                        or ModDependencyCheckStatus.Conflict))));

    private static DependencyNotificationSeverity Classify(ModDependencyCheckResult result) =>
        result.Status switch
        {
            ModDependencyCheckStatus.OptionalMissing => DependencyNotificationSeverity.Low,
            ModDependencyCheckStatus.Unknown or ModDependencyCheckStatus.Ambiguous => DependencyNotificationSeverity.Unknown,
            _ when result.Kind == ModDependencyKind.Optional => DependencyNotificationSeverity.Medium,
            ModDependencyCheckStatus.Missing or ModDependencyCheckStatus.Disabled
                or ModDependencyCheckStatus.VersionMismatch or ModDependencyCheckStatus.Conflict
                => DependencyNotificationSeverity.High,
            _ => DependencyNotificationSeverity.Unknown
        };

    private static string CreateId(ModDependencyCheckResult result) => Hash(JsonSerializer.Serialize(new
    {
        result.GameId,
        result.RootModId,
        result.DeclaringModId,
        result.Kind,
        result.TargetKind,
        result.VersionConstraintKind,
        result.Source,
        Target = result.TargetIdentifier?.Trim().ToUpperInvariant(),
        Requirement = result.RequiredVersion?.Trim().ToUpperInvariant()
    }));

    private static string CreateSignature(Payload payload) => Hash(JsonSerializer.Serialize(new
    {
        payload.GameName,
        payload.ModName,
        payload.Severity,
        payload.Category,
        payload.Result?.Status,
        payload.Result?.Reason,
        payload.Result?.ActualVersion,
        payload.Result?.RawDeclaration,
        payload.Result?.Source,
        payload.Result?.Confidence,
        payload.LoadOrderIssue
    }));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
