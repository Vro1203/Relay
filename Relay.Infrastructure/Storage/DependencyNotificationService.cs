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
    IModLoadOrderService? loadOrders = null,
    ISmartDependencyFinder? smartDependencies = null,
    IGameMismatchEvidence? gameMismatchEvidence = null) : IDependencyNotificationService
{
    private sealed record Payload(
        string GameName,
        string ModName,
        DependencyNotificationSeverity Severity,
        ModDependencyCheckResult? Result,
        ModLoadOrderIssue? LoadOrderIssue = null,
        ModConflictCheckFinding? Conflict = null,
        IReadOnlyList<SmartDependencyMatch>? SmartMatches = null)
    {
        public IReadOnlyList<ModDependencyCheckResult> Results { get; init; } = [];
        public bool IsSearchingDependencies { get; init; }
        public Guid? LookupId { get; init; }
        public bool IsActivationAttempt { get; init; }
        public string Category { get; init; } =
            Conflict is not null ? "Conflict"
                : LoadOrderIssue is null ? "Dependency" : "LoadOrder";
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
        var notifications = await GetAllStoredAsync(cancellationToken);
        if (gameMismatchEvidence is null)
            return notifications;

        var candidates = notifications
            .Where(item => item.Conflict is null && item.LoadOrderIssue is null)
            .GroupBy(item => item.GameId);
        var suppressed = new HashSet<(Guid GameId, Guid ModId)>();
        var gamesById = (await games.GetAllAsync(cancellationToken)).ToDictionary(game => game.Id);
        foreach (var group in candidates)
        {
            if (!gamesById.TryGetValue(group.Key, out var game))
                continue;
            var ids = group.Select(item => item.ModId).ToHashSet();
            foreach (var mod in (await mods.GetByGameAsync(game.Id, cancellationToken)).Where(mod => ids.Contains(mod.Id)))
                if (await gameMismatchEvidence.GetCachedMismatchAsync(game, mod, cancellationToken) is not null)
                    suppressed.Add((game.Id, mod.Id));
        }
        return notifications.Where(item => item.Conflict is not null || item.LoadOrderIssue is not null
            || !suppressed.Contains((item.GameId, item.ModId))).ToArray();
    }

    private async Task<IReadOnlyList<DependencyNotification>> GetAllStoredAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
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
                Results = payload.Results,
                LoadOrderIssue = payload.LoadOrderIssue,
                Conflict = payload.Conflict,
                SmartMatches = payload.SmartMatches ?? [],
                IsSearchingDependencies = payload.IsSearchingDependencies,
                LookupId = payload.LookupId,
                IsActivationAttempt = payload.IsActivationAttempt,
                IsActive = reader.GetBoolean(4),
                IsRead = reader.GetBoolean(5),
                FirstSeenAt = DateTimeOffset.Parse(reader.GetString(6)),
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(7))
            });
        }
        return notifications;
    }

    public Task<IReadOnlyList<DependencyNotification>> SynchronizeAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        CancellationToken cancellationToken = default,
        Guid? activationModId = null,
        bool beginLookup = false) =>
        SynchronizeCoreAsync(game, gameMods, records, false, beginLookup, activationModId, cancellationToken);

    public async Task<IReadOnlyList<DependencyNotification>> EnrichAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        CancellationToken cancellationToken = default,
        Guid? activationModId = null)
    {
        var lookupIds = (await GetAllStoredAsync(cancellationToken))
            .Where(item => item.GameId == game.Id)
            .ToDictionary(item => item.Id, item => item.LookupId, StringComparer.Ordinal);
        try
        {
            return await SynchronizeCoreAsync(game, gameMods, records, true, false, activationModId, cancellationToken, lookupIds);
        }
        finally
        {
            await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
            await connection.OpenAsync(CancellationToken.None);
            foreach (var (id, lookupId) in lookupIds)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE DependencyNotifications
                    SET PayloadJson = json_set(PayloadJson, '$.isSearchingDependencies', json('false'))
                    WHERE Id = $id AND json_extract(PayloadJson, '$.lookupId') IS $lookupId
                        AND json_extract(PayloadJson, '$.isSearchingDependencies') = 1;
                    """;
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$lookupId", (object?)lookupId?.ToString("D") ?? DBNull.Value);
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
    }

    private async Task<IReadOnlyList<DependencyNotification>> SynchronizeCoreAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        bool enrich,
        bool beginLookup,
        Guid? activationModId,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, Guid?>? lookupIds = null)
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
        var lookupId = beginLookup ? Guid.NewGuid() : (Guid?)null;
        var previousNotifications = (await GetAllStoredAsync(cancellationToken))
            .ToDictionary(notification => notification.Id, StringComparer.Ordinal);
        foreach (var record in records)
        {
            var mod = modsById[record.SourceModId];
            if (gameMismatchEvidence is not null
                && await gameMismatchEvidence.GetCachedMismatchAsync(game, mod, cancellationToken) is not null)
            {
                incomplete.Add(mod.Id);
                continue;
            }
            var wasAttempted = previousNotifications.Values.Any(notification =>
                notification.ModId == mod.Id && notification.IsActive && notification.IsActivationAttempt);
            if (!mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                && mod.Id != activationModId && !wasAttempted)
                continue;
            var missing = record.Results
                .Where(ShouldNotify)
                .Where(result =>
                    result.Status is ModDependencyCheckStatus.Missing
                        or ModDependencyCheckStatus.Disabled
                        or ModDependencyCheckStatus.VersionMismatch
                        or ModDependencyCheckStatus.OptionalMissing
                        or ModDependencyCheckStatus.Unknown
                        or ModDependencyCheckStatus.Ambiguous)
                .ToArray();
            if (missing.Length == 0)
                continue;

            var targets = missing
                .Select(result => result.TargetIdentifier)
                .Where(target => !string.IsNullOrWhiteSpace(target))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var matches = new List<SmartDependencyMatch>();
            foreach (var result in missing)
            {
                if (enrich && smartDependencies is not null)
                {
                    try
                    {
                        matches.AddRange(await smartDependencies.FindAsync(result, game.Name, cancellationToken));
                    }
                    catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException)
                    {
                        await logger.WriteAsync("WARNING",
                            $"CONNECT: wyszukiwanie zależności {result.TargetIdentifier}: {exception.Message}", cancellationToken);
                        matches.Add(new SmartDependencyMatch
                        {
                            Name = result.TargetIdentifier ?? mod.Name,
                            Platform = ConnectPlatform.Unknown,
                            RequiredVersion = result.RequiredVersion,
                            RecognitionStatus = SmartDependencyRecognitionStatus.LookupFailed,
                            Diagnostic = exception.Message
                        });
                    }
                }
            }
            matches = matches
                .DistinctBy(match =>
                    $"{match.Platform}|{match.PlatformModId}|{match.OfficialPageUrl}|{match.Name}|{match.RequiredVersion}",
                    StringComparer.OrdinalIgnoreCase)
                .ToList();
            var primary = missing
                .OrderBy(result => result.Depth)
                .ThenBy(result => result.TargetIdentifier, StringComparer.OrdinalIgnoreCase)
                .First();
            var signatureTargets = string.Join("|", targets);
            var id = $"smart-dependency:{game.Id:D}:{mod.Id:D}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signatureTargets))).ToLowerInvariant()[..16]}";
            var sameEvidence = previousNotifications.TryGetValue(id, out var previous)
                && JsonSerializer.Serialize(previous.Results.OrderBy(result => result.RawDeclaration)
                    .ThenBy(result => result.Source), JsonOptions)
                == JsonSerializer.Serialize(missing.OrderBy(result => result.RawDeclaration)
                    .ThenBy(result => result.Source), JsonOptions);
            if (!enrich && sameEvidence)
                matches.AddRange(previous!.SmartMatches);
            var payload = new Payload(
                game.Name,
                mod.Name,
                missing.Any(result => result.IsProblem)
                    ? DependencyNotificationSeverity.High
                    : Classify(primary),
                primary,
                SmartMatches: matches)
            {
                Results = missing,
                IsSearchingDependencies = !enrich && smartDependencies is not null
                    && (beginLookup || sameEvidence && previous!.IsSearchingDependencies),
                LookupId = beginLookup ? lookupId : previous?.LookupId,
                IsActivationAttempt = mod.Id == activationModId || wasAttempted
            };
            findings.TryAdd(id, payload);
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        if (enrich)
        {
            var superseded = false;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT Id, json_extract(PayloadJson, '$.lookupId')
                    FROM DependencyNotifications
                    WHERE GameId = $game AND json_extract(PayloadJson, '$.category') = 'Dependency';
                    """;
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (!findings.ContainsKey(reader.GetString(0)))
                        continue;
                    var expected = lookupIds?.GetValueOrDefault(reader.GetString(0));
                    var actual = reader.IsDBNull(1) ? (Guid?)null : Guid.Parse(reader.GetString(1));
                    superseded |= actual != expected;
                }
            }
            if (superseded)
            {
                await transaction.RollbackAsync(cancellationToken);
                await logger.WriteAsync("INFO", $"Discarded superseded CONNECT dependency lookup for game {game.Id}.", cancellationToken);
                return await GetAllAsync(cancellationToken);
            }
        }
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
        {
            if (!enrich)
                throw new InvalidOperationException("Dane zmieniły się przed aktualizacją powiadomień zależności.");
            await transaction.RollbackAsync(cancellationToken);
            await logger.WriteAsync("INFO", $"Discarded CONNECT dependency lookup for game {game.Id}: CHECK evidence changed.", cancellationToken);
            return await GetAllAsync(cancellationToken);
        }
        foreach (var (id, payload) in findings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var signature = CreateSignature(payload);
            var sourceModId = (payload.Result
                ?? throw new InvalidOperationException("Powiadomienie zależności nie ma wyniku CHECK."))
                .RootModId;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO DependencyNotifications
                    (Id, GameId, ModId, PayloadJson, Signature, IsActive, IsRead, FirstSeenAt, UpdatedAt)
                VALUES ($id, $game, $mod, $payload, $signature, 1, 0, $now, $now)
                ON CONFLICT(Id) DO UPDATE SET
                    PayloadJson = excluded.PayloadJson,
                    IsRead = CASE WHEN IsActive = 0 OR Signature <> excluded.Signature OR $activationAttempt = 1
                                  THEN 0 ELSE IsRead END,
                    UpdatedAt = CASE WHEN IsActive = 0 OR Signature <> excluded.Signature
                                          OR ($activationAttempt = 1 AND IsRead = 1)
                                     THEN excluded.UpdatedAt ELSE UpdatedAt END,
                    Signature = excluded.Signature,
                    IsActive = 1;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
            command.Parameters.AddWithValue("$mod", sourceModId.ToString("D"));
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(payload, JsonOptions));
            command.Parameters.AddWithValue("$signature", signature);
            command.Parameters.AddWithValue("$now", now);
            command.Parameters.AddWithValue("$activationAttempt",
                !enrich && activationModId == sourceModId ? 1 : 0);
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
            if (payload.Category != "Dependency")
                continue;
            if (findings.ContainsKey(id) || incomplete.Contains(modId)
                || (modsById.TryGetValue(modId, out var mod)
                    && !mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                    && !payload.IsActivationAttempt))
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
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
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
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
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
            await transaction.RollbackAsync(cancellationToken);
            await logger.WriteAsync(
                "INFO",
                $"SORT notification synchronization deferred for game {game.Id}: saved evidence is stale "
                    + $"(saved {record.Snapshot}, current {current}); existing findings were preserved.",
                cancellationToken);
            return;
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
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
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

    public async Task<IReadOnlyList<DependencyNotification>> SynchronizeConflictAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModConflictCheckRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(record);
        if (record.GameId != game.Id)
            throw new ArgumentException("Powiadomienie konfliktu wymaga tej samej gry.");

        var modsById = mods.ToDictionary(mod => mod.Id);
        var findings = record.Findings
            .Where(finding =>
                finding.IsActiveConflict
                && finding.State is ModConflictState.FileConflict
                    or ModConflictState.PotentialConflict
                    or ModConflictState.DeclaredConflict)
            .ToArray();

        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.ToString("O");

        foreach (var finding in findings)
        {
            var modId = finding.ModIds.First(id =>
                modsById.TryGetValue(id, out var mod)
                && mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase));
            var mod = modsById[modId];
            var severity = finding.Severity switch
            {
                ModConflictSeverity.Critical => DependencyNotificationSeverity.High,
                ModConflictSeverity.Major => DependencyNotificationSeverity.High,
                ModConflictSeverity.Medium => DependencyNotificationSeverity.Medium,
                ModConflictSeverity.Minor => DependencyNotificationSeverity.Low,
                _ => DependencyNotificationSeverity.Unknown
            };
            var id = "conflict:" + finding.EdgeId.ToString("N");
            var payload = new Payload(
                game.Name,
                mod.Name,
                severity,
                null,
                null,
                finding);
            var signature = CreateSignature(payload);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO DependencyNotifications
                    (Id, GameId, ModId, PayloadJson, Signature, IsActive, IsRead, FirstSeenAt, UpdatedAt)
                VALUES
                    ($id, $game, $mod, $payload, $signature, 1, 0, $now, $now)
                ON CONFLICT(Id) DO UPDATE SET
                    PayloadJson = excluded.PayloadJson,
                    Signature = excluded.Signature,
                    ModId = excluded.ModId,
                    IsActive = 1,
                    IsRead = CASE WHEN Signature <> excluded.Signature THEN 0 ELSE IsRead END,
                    UpdatedAt = CASE WHEN Signature <> excluded.Signature THEN excluded.UpdatedAt ELSE UpdatedAt END;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
            command.Parameters.AddWithValue("$mod", modId.ToString("D"));
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(payload, JsonOptions));
            command.Parameters.AddWithValue("$signature", signature);
            command.Parameters.AddWithValue("$now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var deactivate = connection.CreateCommand())
        {
            deactivate.Transaction = transaction;
            deactivate.CommandText = """
                UPDATE DependencyNotifications
                SET IsActive = 0
                WHERE GameId = $game
                  AND IsActive = 1
                  AND substr(Id, 1, 9) = 'conflict:';
                """;
            deactivate.Parameters.AddWithValue("$game", game.Id.ToString("D"));
            await deactivate.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var finding in findings)
        {
            await using var reactivate = connection.CreateCommand();
            reactivate.Transaction = transaction;
            reactivate.CommandText = """
                UPDATE DependencyNotifications
                SET IsActive = 1
                WHERE Id = $id;
                """;
            reactivate.Parameters.AddWithValue(
                "$id",
                "conflict:" + finding.EdgeId.ToString("N"));
            await reactivate.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return await GetAllAsync(cancellationToken);
    }

    public async Task<DependencyNotificationRefreshResult> RefreshBackgroundAsync(
        CancellationToken cancellationToken = default)
    {
        var failures = new List<BackgroundVerificationIssue>();
        foreach (var game in await games.GetAllAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!operations.TryBeginVerification(game.Id, cancellationToken, out var verification))
                continue;
            using var verificationLease = verification!;
            var version = verificationLease.Version;
            var gameToken = verificationLease.CancellationToken;
            try
            {
                if (await runningGames.IsRunningAsync(game, gameToken)
                    || await safeScans.HasPendingRecoveryAsync(game.Id, gameToken)
                    || !operations.IsVerificationVersionCurrent(game.Id, version))
                    continue;

                var gameMods = await mods.GetByGameAsync(game.Id, gameToken);
                var stale = gameMods.Where(mod => !library.IsIdentityCurrent(mod)).Select(mod => mod.Id).ToHashSet();
                var deployment = await library.VerifyDeploymentStateAsync(game, gameMods, gameToken);
                var records = await checks.EvaluateAsync(game, gameMods, deployment, stale, gameToken);
                if (operations.IsVerificationVersionCurrent(game.Id, version))
                    await SynchronizeAsync(game, gameMods, records, gameToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (gameToken.IsCancellationRequested)
            {
                await logger.WriteAsync("INFO", $"Background dependency verification yielded to a user operation for game {game.Id}.", cancellationToken);
            }
            catch (Exception exception)
            {
                await logger.WriteAsync("ERROR", $"Background dependency notification verification failed for game {game.Id}: {exception}", cancellationToken);
                failures.Add(new BackgroundVerificationIssue
                {
                    GameId = game.Id,
                    GameName = game.Name,
                    Code = "BackgroundDependencyVerificationFailed",
                    Path = game.InstallPath,
                    Description = $"Weryfikacja zależności gry {game.Name} nie powiodła się: {exception.GetType().Name}: {exception.Message}"
                });
            }
        }
        return new DependencyNotificationRefreshResult
        {
            Notifications = await GetAllAsync(cancellationToken),
            Issues = failures
        };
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
        payload.Results,
        payload.SmartMatches,
        payload.LoadOrderIssue
    }));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
