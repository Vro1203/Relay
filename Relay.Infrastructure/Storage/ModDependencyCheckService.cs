using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;

namespace Relay.Infrastructure.Storage;

public sealed class ModDependencyCheckService(
    AppDataPaths paths,
    IModDependencyGraphService graphService,
    IModLoadOrderService? loadOrderService = null,
    IDiagnosticsService? diagnostics = null,
    IOperationLogger? logger = null) : IModDependencyCheckService
{
    private const string SnapshotVersionPrefix = "dependency-check-v2:";
    private sealed record VersionParts(int[] Values);
    private sealed record VersionBounds(
        VersionParts? Lower,
        bool LowerInclusive,
        VersionParts? Upper,
        bool UpperInclusive);
    private sealed record ExternalLoader(bool IsInstalled, bool HasPartialInstallation, string? Version);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public Task<IReadOnlyList<ModDependencyCheckRecord>> CheckAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModDeploymentVerificationResult deploymentState,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        CancellationToken cancellationToken = default,
        IProgress<ModDependencyCheckProgress>? progress = null) =>
        DiagnosticsPerformanceTracker.MeasureAsync(
            diagnostics,
            logger,
            "MECHANIZM",
            "CHECK",
            game,
            () => EvaluateCoreAsync(
                game, mods, deploymentState, staleIdentityModIds, true, cancellationToken, progress),
            cancellationToken);

    public Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluateAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModDeploymentVerificationResult deploymentState,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        CancellationToken cancellationToken = default) =>
        DiagnosticsPerformanceTracker.MeasureAsync(
            diagnostics,
            logger,
            "MECHANIZM",
            "BackgroundEvaluation",
            game,
            () => EvaluateCoreAsync(
                game, mods, deploymentState, staleIdentityModIds, false, cancellationToken, null),
            cancellationToken);

    public async Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluatePlannedAsync(
        Game game,
        IReadOnlyList<Mod> persistedMods,
        IReadOnlyList<Mod> plannedMods,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(persistedMods);
        ArgumentNullException.ThrowIfNull(plannedMods);
        if (!PlannedModSetValidator.MatchesPersistedSnapshot(game.Id, persistedMods, plannedMods))
        {
            throw new ArgumentException(
                "Plan CHECK może zmieniać wyłącznie status lub dane jednej wersji istniejącego moda.");
        }

        var snapshotBeforeGraph = await CaptureSnapshotAsync(game, persistedMods, cancellationToken);
        var plannedGraph = await graphService.GetGraphForPlannedModsAsync(
            game.Id,
            plannedMods,
            cancellationToken);
        var noDeploymentIssues = new ModDeploymentVerificationResult
        {
            Issues = [],
            RequiredBackupPaths = []
        };
        return await DiagnosticsPerformanceTracker.MeasureAsync(
            diagnostics,
            logger,
            "MECHANIZM",
            "PlannedEvaluation",
            game,
            () => EvaluateCoreAsync(
                game,
                plannedMods,
                noDeploymentIssues,
                staleIdentityModIds,
                persist: false,
                cancellationToken: cancellationToken,
                progress: null,
                snapshotMods: persistedMods,
                graphOverride: plannedGraph,
                expectedSnapshot: snapshotBeforeGraph),
            cancellationToken);
    }

    private async Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluateCoreAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModDeploymentVerificationResult deploymentState,
        IReadOnlySet<Guid>? staleIdentityModIds,
        bool persist,
        CancellationToken cancellationToken,
        IProgress<ModDependencyCheckProgress>? progress,
        IReadOnlyList<Mod>? snapshotMods = null,
        ModDependencyGraph? graphOverride = null,
        string? expectedSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(deploymentState);
        if (game.Id == Guid.Empty)
            throw new ArgumentException("Id gry nie może być pusty.", nameof(game));
        if (mods.Any(mod => mod.GameId != game.Id))
            throw new ArgumentException("Wyniki CHECK mogą zawierać tylko mody wybranej gry.", nameof(mods));

        var currentSnapshotMods = snapshotMods ?? mods;
        var snapshot = await CaptureSnapshotAsync(game, currentSnapshotMods, cancellationToken);
        if (expectedSnapshot is not null
            && !string.Equals(expectedSnapshot, snapshot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Dane gry lub grafu zmieniły się podczas przygotowania planowanego CHECK.");
        }
        var graph = graphOverride ?? await graphService.GetGraphAsync(game.Id, cancellationToken);
        var externalLoaders = await Task.Run(
            () => InspectExternalLoaders(game, graph),
            cancellationToken);
        var modsById = mods.ToDictionary(mod => mod.Id);
        var edgesBySource = graph.Edges
            .GroupBy(edge => edge.SourceModId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var nodesByKey = graph.Nodes.ToDictionary(node => node.Key, StringComparer.Ordinal);
        var sourcesById = graph.Sources.ToDictionary(source => source.SourceModId);
        var cyclesByMod = new Dictionary<Guid, Guid[]>();
        foreach (var cycle in graph.Cycles)
        {
            var members = cycle.ModIds.Distinct().Order().ToArray();
            foreach (var member in members)
                cyclesByMod.TryAdd(member, members);
        }
        var deploymentIssuesByMod = deploymentState.Issues
            .Where(issue => issue.ModId.HasValue)
            .GroupBy(issue => issue.ModId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var hasGlobalDeploymentIssue = deploymentState.Issues.Any(issue => !issue.ModId.HasValue);
        var checkedAt = DateTimeOffset.UtcNow;
        var records = new List<ModDependencyCheckRecord>(mods.Count);
        progress?.Report(new ModDependencyCheckProgress(0, mods.Count));

        foreach (var root in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var results = new List<ModDependencyCheckResult>();
            var visited = new HashSet<Guid> { root.Id };
            var pending = new Queue<(Guid ModId, int Depth)>();
            pending.Enqueue((root.Id, 0));

            while (pending.TryDequeue(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!modsById.TryGetValue(current.ModId, out var declaringMod))
                    continue;

                var analysisStatus = sourcesById.TryGetValue(current.ModId, out var source)
                    ? source.Status
                    : declaringMod.Identity?.DependencyAnalysis.Status
                        ?? ModDependencyAnalysisStatus.NotAnalyzed;

                var selfReferenceOnly = analysisStatus == ModDependencyAnalysisStatus.Ambiguous
                    && source is not null
                    && source.Diagnostics.Count > 0
                    && source.Diagnostics.All(diagnostic => diagnostic.StartsWith(
                        "Mod deklaruje zależność od samego siebie:", StringComparison.Ordinal));
                if (staleIdentityModIds?.Contains(current.ModId) == true)
                {
                    results.Add(CreateUnknownResult(
                        game.Id,
                        root.Id,
                        current.ModId,
                        analysisStatus,
                        source?.ContentSha256 ?? declaringMod.Identity?.ContentSha256 ?? string.Empty,
                        source?.AnalyzedAt ?? declaringMod.Identity?.DependencyAnalysis.AnalyzedAt,
                        current.Depth,
                        "Tożsamość pozostała nieaktualna po próbie odświeżenia; stare deklaracje nie zostały użyte.",
                        isProblem: false));
                    continue;
                }

                if (!edgesBySource.TryGetValue(current.ModId, out var outgoing)
                    || outgoing.Length == 0)
                {
                    if (!analysisStatus.IsConclusive())
                    {
                        results.Add(CreateUnknownResult(
                            game.Id,
                            root.Id,
                            current.ModId,
                            analysisStatus,
                            source?.ContentSha256 ?? declaringMod.Identity?.ContentSha256 ?? string.Empty,
                            source?.AnalyzedAt ?? declaringMod.Identity?.DependencyAnalysis.AnalyzedAt,
                            current.Depth,
                            DescribeAnalysisStatus(analysisStatus),
                            IsActionableAnalysisStatus(analysisStatus)));
                    }
                    continue;
                }

                if (!analysisStatus.IsConclusive() && !selfReferenceOnly)
                {
                    results.Add(CreateUnknownResult(
                        game.Id,
                        root.Id,
                        current.ModId,
                        analysisStatus,
                        source?.ContentSha256 ?? string.Empty,
                        source?.AnalyzedAt,
                        current.Depth,
                        DescribeAnalysisStatus(analysisStatus),
                        IsActionableAnalysisStatus(analysisStatus)));
                    continue;
                }

                foreach (var edge in outgoing)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nodesByKey.TryGetValue(edge.TargetNodeKey, out var targetNode);
                    var result = Evaluate(
                        game,
                        root,
                        declaringMod,
                        edge,
                        targetNode,
                        modsById,
                        externalLoaders,
                        staleIdentityModIds,
                        deploymentIssuesByMod,
                        hasGlobalDeploymentIssue,
                        analysisStatus,
                        current.Depth);
                    results.Add(result);

                    if (edge.Kind is ModDependencyKind.Required or ModDependencyKind.Optional
                        && edge.TargetRelayModId is Guid targetModId
                        && !edge.IsBundledInPackage
                        && (edge.Kind != ModDependencyKind.Optional
                            || result.Status == ModDependencyCheckStatus.Satisfied)
                        && visited.Add(targetModId))
                    {
                        pending.Enqueue((targetModId, current.Depth + 1));
                    }
                }
            }

            MarkContradictoryRequirements(results);
            var cycleModIds = cyclesByMod.GetValueOrDefault(root.Id) ?? [];
            records.Add(new ModDependencyCheckRecord
            {
                GameId = game.Id,
                SourceModId = root.Id,
                CheckedAt = checkedAt,
                Snapshot = snapshot,
                Results = results,
                CycleModIds = cycleModIds
            });
            progress?.Report(new ModDependencyCheckProgress(records.Count, mods.Count));
        }

        if (persist)
        {
            await SaveResultsAsync(game, mods, snapshot, records, cancellationToken);
            if (loadOrderService is not null)
                await loadOrderService.RefreshAsync(game, cancellationToken, staleIdentityModIds);
        }
        else if (!string.Equals(
                     snapshot,
                     await CaptureSnapshotAsync(game, currentSnapshotMods, cancellationToken),
                     StringComparison.Ordinal))
            throw new InvalidOperationException("Dane gry lub modów zmieniły się podczas weryfikacji zależności.");
        return records;
    }

    public async Task<IReadOnlyList<ModDependencyCheckRecord>> GetResultsAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        if (gameId == Guid.Empty)
            throw new ArgumentException("Id gry nie może być pusty.", nameof(gameId));

        var mods = await new SqliteModRepository(paths).GetByGameAsync(gameId, cancellationToken);
        if (await Task.Run(
            () => mods.Any(mod => !ModIdentityAnalyzer.IsCurrent(mod.Identity, mod)),
            cancellationToken))
            return [];

        paths.EnsureDirectories();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ResultsJson
            FROM ModDependencyCheckResults
            WHERE GameId = $gameId
            ORDER BY SourceModId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        var records = new List<ModDependencyCheckRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var record = JsonSerializer.Deserialize<ModDependencyCheckRecord>(
                    reader.GetString(0),
                    JsonOptions)
                ?? throw new JsonException("Nie można odczytać wyniku Dependency CHECK.");
            if (!record.Snapshot.StartsWith(SnapshotVersionPrefix, StringComparison.Ordinal))
                return [];
            records.Add(record);
        }

        return records;
    }

    private async Task SaveResultsAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        string expectedSnapshot,
        IReadOnlyList<ModDependencyCheckRecord> records,
        CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
            cancellationToken);
        var currentSnapshot = await CaptureSnapshotAsync(connection, transaction, game, mods, cancellationToken);
        if (!string.Equals(expectedSnapshot, currentSnapshot, StringComparison.Ordinal))
            throw new InvalidOperationException("Dane gry lub modów zmieniły się podczas CHECK; uruchom CHECK ponownie.");
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM ModDependencyCheckResults WHERE GameId = $gameId;";
            delete.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO ModDependencyCheckResults (GameId, SourceModId, ResultsJson, CheckedAt)
                VALUES ($gameId, $sourceModId, $resultsJson, $checkedAt);
                """;
            insert.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
            insert.Parameters.AddWithValue("$sourceModId", record.SourceModId.ToString("D"));
            insert.Parameters.AddWithValue("$resultsJson", JsonSerializer.Serialize(record, JsonOptions));
            insert.Parameters.AddWithValue("$checkedAt", record.CheckedAt.ToString("O"));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<string> CaptureSnapshotAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var snapshot = await CaptureSnapshotAsync(connection, transaction, game, mods, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return snapshot;
    }

    internal static async Task<string> CaptureSnapshotAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var modsById = mods.ToDictionary(mod => mod.Id.ToString("D"), StringComparer.OrdinalIgnoreCase);
        var seenMods = 0;
        var seenGame = false;
        var queries = new[]
        {
            "SELECT Id, Name, InstallPath, Version, ExecutablePath, EngineName, ProfileId FROM Games WHERE Id = $gameId;",
            """
            SELECT Id, Name, Version, ArchivePath, ArchiveSize, Format, ModType, Status,
                   CopiedFilesJson, BackupFilesJson, DeploymentFilesJson, DeploymentMethod, ErrorMessage, IdentityJson
            FROM Mods WHERE GameId = $gameId ORDER BY Id;
            """,
            "SELECT * FROM ModDependencyGraphSources WHERE GameId = $gameId ORDER BY SourceModId;",
            "SELECT * FROM ModDependencyGraphDeclarations WHERE GameId = $gameId ORDER BY SourceModId, DeclarationIndex;",
            """
            SELECT ModId, Platform, PackageId, Status, RecognitionMethod, EvidenceJson, LastVerifiedAt IS NOT NULL
            FROM ModConnectSources WHERE GameId = $gameId AND Platform = 'Thunderstore' ORDER BY ModId;
            """,
            "SELECT * FROM DeploymentRegistry WHERE GameId = $gameId ORDER BY ModId, DestinationPath;"
        };
        for (var index = 0; index < queries.Length; index++)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = queries[index];
            command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new object?[reader.FieldCount];
                for (var column = 0; column < values.Length; column++)
                    values[column] = reader.IsDBNull(column) ? null : reader.GetValue(column);
                if (index == 0)
                {
                    seenGame = true;
                    if (!Equals(values[1], game.Name.Trim())
                        || !Equals(values[2], Path.GetFullPath(game.InstallPath))
                        || !Equals(values[3], game.Version)
                        || !Equals(values[4], game.ExecutablePath))
                        throw new InvalidOperationException("Dane gry zmieniły się przed CHECK; uruchom CHECK ponownie.");
                }
                else if (index == 1)
                {
                    seenMods++;
                    if (values[0] is not string id || !modsById.TryGetValue(id, out var mod))
                        throw new InvalidOperationException("Lista modów zmieniła się przed CHECK; uruchom CHECK ponownie.");
                    object?[] expected =
                    [
                        mod.Id.ToString("D"), mod.Name, mod.Version, mod.ArchivePath, mod.ArchiveSize,
                        mod.Format, mod.ModType, mod.Status, mod.CopiedFilesJson, mod.BackupFilesJson,
                        mod.DeploymentFilesJson, mod.DeploymentMethod, mod.ErrorMessage,
                        mod.Identity is null ? null : JsonSerializer.Serialize(mod.Identity)
                    ];
                    if (!values.SequenceEqual(expected))
                        throw new InvalidOperationException("Dane moda zmieniły się przed CHECK; uruchom CHECK ponownie.");
                }
                hash.AppendData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(values)));
                hash.AppendData([0x0A]);
            }
            hash.AppendData([0x00]);
        }
        if (!seenGame || seenMods != mods.Count)
            throw new InvalidOperationException("Gra lub lista modów zmieniła się przed CHECK; uruchom CHECK ponownie.");
        return SnapshotVersionPrefix + Convert.ToHexString(hash.GetHashAndReset());
    }

    private static ModDependencyCheckResult Evaluate(
        Game game,
        Mod root,
        Mod declaringMod,
        ModDependencyGraphEdge edge,
        ModDependencyGraphNode? targetNode,
        IReadOnlyDictionary<Guid, Mod> modsById,
        IReadOnlyDictionary<string, ExternalLoader> externalLoaders,
        IReadOnlySet<Guid>? staleIdentityModIds,
        IReadOnlyDictionary<Guid, BackgroundVerificationIssue[]> deploymentIssuesByMod,
        bool hasGlobalDeploymentIssue,
        ModDependencyAnalysisStatus analysisStatus,
        int depth)
    {
        var targetId = edge.TargetIdentifier;
        var targetModId = edge.TargetRelayModId;
        var actualVersion = targetNode?.Version;
        var requiredVersion = edge.VersionRequirement ?? edge.TargetVersion;
        var constraintKind = edge.VersionConstraintKind;
        var status = ModDependencyCheckStatus.Unknown;
        string reason;
        var isProblem = false;

        if (edge.IsTargetAmbiguous)
        {
            status = ModDependencyCheckStatus.Ambiguous;
            reason = "Kilka modów odpowiada temu typowanemu identyfikatorowi.";
            isProblem = true;
        }
        else if (targetModId is Guid staleTarget
            && staleIdentityModIds?.Contains(staleTarget) == true
            && !edge.IsBundledInPackage)
        {
            reason = "Tożsamość celu jest nieaktualna; nie można potwierdzić jego zgodności.";
            isProblem = true;
        }
        else if (edge.Confidence == ModIdentityConfidence.Unknown
            || (string.IsNullOrWhiteSpace(targetId)
                && edge.Kind != ModDependencyKind.GameVersion))
        {
            reason = "Deklaracja nie zawiera wiarygodnego identyfikatora celu.";
            isProblem = true;
        }
        else if (edge.IsSelfReference)
        {
            reason = "Deklaracja wskazuje ten sam mod; cykl pozostaje informacją, nie blokadą.";
        }
        else if (edge.Kind is ModDependencyKind.LoadBefore or ModDependencyKind.LoadPriority)
        {
            status = ModDependencyCheckStatus.Satisfied;
            reason = "Deklaracja informacyjna; CHECK nie zmienia kolejności ładowania.";
        }
        else if (edge.Kind is ModDependencyKind.GameVersion)
        {
            status = EvaluateVersion(game.Version, requiredVersion, constraintKind, out reason);
            isProblem = status is ModDependencyCheckStatus.VersionMismatch
                or ModDependencyCheckStatus.Unknown;
            actualVersion = game.Version;
        }
        else if (edge.Kind is ModDependencyKind.Game)
        {
            if (!string.IsNullOrWhiteSpace(targetId)
                && targetId.Equals(game.Name, StringComparison.OrdinalIgnoreCase))
            {
                status = ModDependencyCheckStatus.Satisfied;
                reason = "Zadeklarowana gra odpowiada nazwie gry w bibliotece.";
            }
            else
            {
                reason = "Nie można jednoznacznie porównać wewnętrznego identyfikatora gry.";
                isProblem = true;
            }
        }
        else if (edge.Kind is ModDependencyKind.GameProcess)
        {
            var executable = Path.GetFileName(game.ExecutablePath);
            if (!string.IsNullOrWhiteSpace(executable)
                && executable.Equals(targetId, StringComparison.OrdinalIgnoreCase))
            {
                status = ModDependencyCheckStatus.Satisfied;
                reason = "Wymagany proces odpowiada skonfigurowanemu plikowi wykonywalnemu gry.";
            }
            else
            {
                reason = "Nie można potwierdzić wymaganego procesu gry.";
                isProblem = true;
            }
        }
        else if (edge.Kind is ModDependencyKind.Runtime or ModDependencyKind.Platform
            or ModDependencyKind.LoaderBuild)
        {
            reason = "Brak wiarygodnego, bieżącego odczytu środowiska lub kompilacji.";
            isProblem = true;
        }
        else if (edge.Kind is ModDependencyKind.Incompatible)
        {
            if (targetModId is null && edge.TargetKind == ModDependencyTargetKind.Loader
                && targetId is not null && externalLoaders.TryGetValue(targetId, out var loader))
            {
                if (loader.IsInstalled)
                {
                    status = ModDependencyCheckStatus.Conflict;
                    reason = "Zadeklarowany niekompatybilny loader jest zainstalowany.";
                    isProblem = true;
                }
                else if (loader.HasPartialInstallation)
                {
                    reason = "Nie można potwierdzić stanu niekompatybilnego loadera.";
                    isProblem = true;
                }
                else
                {
                    status = ModDependencyCheckStatus.Satisfied;
                    reason = "Nie wykryto niekompatybilnego loadera w wybranym folderze gry.";
                }
            }
            else if (targetModId is null
                && edge.TargetKind is ModDependencyTargetKind.Loader
                    or ModDependencyTargetKind.Assembly or ModDependencyTargetKind.Library)
            {
                reason = "Nie można potwierdzić nieobecności niezarządzanego celu niekompatybilnego.";
                isProblem = true;
            }
            else if (targetModId is null || targetNode?.IsInstalled != true)
            {
                status = ModDependencyCheckStatus.Satisfied;
                reason = "Zadeklarowany niekompatybilny cel nie jest aktywnie wdrożony.";
            }
            else if (hasGlobalDeploymentIssue
                || HasDeploymentProblem(targetModId.Value, deploymentIssuesByMod))
            {
                status = ModDependencyCheckStatus.Unknown;
                reason = "Nie można potwierdzić stanu wdrożenia celu niekompatybilnego.";
                isProblem = true;
            }
            else
            {
                status = ModDependencyCheckStatus.Conflict;
                reason = "Zadeklarowany niekompatybilny mod jest aktywny.";
                isProblem = true;
            }
        }
        else if (edge.TargetKind == ModDependencyTargetKind.Loader
            && targetModId is null
            && targetId is not null)
        {
            if (!externalLoaders.TryGetValue(targetId, out var loader))
            {
                reason = "Nie można potwierdzić stanu tego loadera w wybranym folderze gry.";
                isProblem = true;
            }
            else if (loader.IsInstalled)
            {
                actualVersion = loader.Version;
                status = EvaluateVersion(actualVersion, requiredVersion, constraintKind, out reason);
                isProblem = status is ModDependencyCheckStatus.VersionMismatch
                    or ModDependencyCheckStatus.Unknown;
            }
            else if (loader.HasPartialInstallation)
            {
                reason = "Wykryto niepełną instalację loadera; nie można potwierdzić jego działania.";
                isProblem = true;
            }
            else
            {
                status = edge.Kind == ModDependencyKind.Optional
                    ? ModDependencyCheckStatus.OptionalMissing
                    : ModDependencyCheckStatus.Missing;
                reason = "Nie wykryto loadera w wybranym folderze gry.";
                isProblem = edge.Kind != ModDependencyKind.Optional;
            }
        }
        else
        {
            var isOptional = edge.Kind is ModDependencyKind.Optional;
            if (targetModId is null || targetNode is null || !targetNode.IsInLibrary)
            {
                if (edge.Confidence == ModIdentityConfidence.Inferred)
                {
                    status = ModDependencyCheckStatus.Unknown;
                    reason = "Cel wywnioskowano z metadanych, ale nie udało się potwierdzić jego obecności.";
                    isProblem = true;
                }
                else
                {
                    status = isOptional
                        ? ModDependencyCheckStatus.OptionalMissing
                        : ModDependencyCheckStatus.Missing;
                    reason = isOptional
                        ? "Opcjonalny cel nie jest zainstalowany."
                        : "Wymagany cel nie występuje w bibliotece tej gry.";
                    isProblem = !isOptional;
                }
            }
            else if (!targetNode.IsInstalled)
            {
                status = isOptional
                    ? ModDependencyCheckStatus.OptionalMissing
                    : ModDependencyCheckStatus.Disabled;
                reason = isOptional
                    ? "Opcjonalny cel jest wyłączony."
                    : "Wymagany cel istnieje w bibliotece, ale jest wyłączony.";
                isProblem = !isOptional;
            }
            else if (!modsById.ContainsKey(targetModId.Value))
            {
                status = ModDependencyCheckStatus.Missing;
                reason = "Graf wskazuje cel spoza zestawu modów bieżącej gry.";
                isProblem = true;
            }
            else if (hasGlobalDeploymentIssue)
            {
                status = ModDependencyCheckStatus.Unknown;
                reason = "Nie można potwierdzić wdrożenia celu z powodu błędu weryfikacji gry.";
                isProblem = true;
            }
            else if (HasDeploymentProblem(targetModId.Value, deploymentIssuesByMod))
            {
                status = ModDependencyCheckStatus.Missing;
                reason = "Mod jest aktywny, ale jego wdrożenie nie przeszło weryfikacji.";
                isProblem = true;
            }
            else if (edge.Kind is ModDependencyKind.LoaderVersion
                || !string.IsNullOrWhiteSpace(requiredVersion))
            {
                status = EvaluateVersion(actualVersion, requiredVersion, constraintKind, out reason);
                isProblem = status is ModDependencyCheckStatus.VersionMismatch
                    or ModDependencyCheckStatus.Unknown;
            }
            else
            {
                status = ModDependencyCheckStatus.Satisfied;
                reason = "Cel jest obecny, aktywny i ma zweryfikowane wdrożenie.";
            }
        }

        return new ModDependencyCheckResult
        {
            GameId = game.Id,
            RootModId = root.Id,
            DeclaringModId = declaringMod.Id,
            Status = status,
            Kind = edge.Kind,
            TargetKind = edge.TargetKind,
            TargetIdentifier = targetId,
            TargetModId = targetModId,
            RequiredVersion = requiredVersion,
            ActualVersion = actualVersion,
            VersionConstraintKind = constraintKind,
            RawDeclaration = edge.RawDeclaration,
            Source = edge.Source,
            Confidence = edge.Confidence,
            AnalysisStatus = analysisStatus,
            SourceContentSha256 = edge.SourceContentSha256,
            AnalyzedAt = edge.AnalyzedAt,
            Depth = depth,
            Reason = reason,
            IsProblem = isProblem
        };
    }

    private static IReadOnlyDictionary<string, ExternalLoader> InspectExternalLoaders(
        Game game,
        ModDependencyGraph graph)
    {
        var loaders = new Dictionary<string, ExternalLoader>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(game.InstallPath))
            return loaders;

        var names = graph.Edges
            .Where(edge => edge.TargetKind == ModDependencyTargetKind.Loader
                && edge.TargetRelayModId is null
                && edge.TargetIdentifier is not null)
            .Select(edge => edge.TargetIdentifier!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Contains("BepInEx"))
        {
            var installation = BepInExInspector.DetectInstallation(game.InstallPath, game.ExecutablePath);
            var verifiedVersion = BepInExInspector.ReadVerifiedCoreVersion(game.InstallPath);
            loaders["BepInEx"] = new ExternalLoader(
                installation.IsInstalled && verifiedVersion is not null,
                installation.HasCore || installation.HasWinHttpProxy || installation.HasDoorstopConfig,
                verifiedVersion);
        }
        if (names.Contains("MelonLoader"))
        {
            var installation = MelonLoaderInspector.DetectInstallation(game.InstallPath, game.ExecutablePath);
            loaders["MelonLoader"] = new ExternalLoader(
                installation.IsInstalled,
                installation.HasCore || installation.HasProxy,
                installation.Version);
        }
        return loaders;
    }

    private static ModDependencyCheckResult CreateUnknownResult(
        Guid gameId,
        Guid rootModId,
        Guid declaringModId,
        ModDependencyAnalysisStatus analysisStatus,
        string contentSha256,
        DateTimeOffset? analyzedAt,
        int depth,
        string reason,
        bool isProblem = false) =>
        new()
        {
            GameId = gameId,
            RootModId = rootModId,
            DeclaringModId = declaringModId,
            Status = ModDependencyCheckStatus.Unknown,
            Kind = ModDependencyKind.Analysis,
            TargetKind = ModDependencyTargetKind.Mod,
            RawDeclaration = string.Empty,
            Source = string.Empty,
            Confidence = ModIdentityConfidence.Unknown,
            AnalysisStatus = analysisStatus,
            SourceContentSha256 = contentSha256,
            AnalyzedAt = analyzedAt,
            Depth = depth,
            Reason = reason,
            IsProblem = isProblem
        };

    private static string DescribeAnalysisStatus(ModDependencyAnalysisStatus status) => status switch
    {
        ModDependencyAnalysisStatus.NotAnalyzed => "Analiza zależności nie została jeszcze wykonana.",
        ModDependencyAnalysisStatus.Analyzing => "Analiza zależności jest w toku.",
        ModDependencyAnalysisStatus.ManifestNotFound => "Nie znaleziono wymaganego manifestu; zależności pozostają nieznane.",
        ModDependencyAnalysisStatus.AnalysisFailed or ModDependencyAnalysisStatus.Failed =>
            "Analiza zależności zakończyła się błędem.",
        ModDependencyAnalysisStatus.Partial => "Analiza zależności jest niepełna.",
        ModDependencyAnalysisStatus.Ambiguous => "Deklaracje zależności są niejednoznaczne.",
        _ => "Brak obsługiwanych metadanych; zależności pozostają nieznane."
    };

    private static bool IsActionableAnalysisStatus(ModDependencyAnalysisStatus status) =>
        status is ModDependencyAnalysisStatus.ManifestNotFound
            or ModDependencyAnalysisStatus.Failed
            or ModDependencyAnalysisStatus.AnalysisFailed
            or ModDependencyAnalysisStatus.Partial
            or ModDependencyAnalysisStatus.Ambiguous;

    private static bool HasDeploymentProblem(
        Guid modId,
        IReadOnlyDictionary<Guid, BackgroundVerificationIssue[]> issuesByMod) =>
        issuesByMod.TryGetValue(modId, out var issues) && issues.Length > 0;

    private static ModDependencyCheckStatus EvaluateVersion(
        string? actual,
        string? required,
        ModDependencyVersionConstraintKind kind,
        out string reason)
    {
        if (string.IsNullOrWhiteSpace(required))
        {
            reason = "Deklaracja nie określa wymaganej wersji.";
            return ModDependencyCheckStatus.Satisfied;
        }

        if (string.IsNullOrWhiteSpace(actual))
        {
            reason = $"Nie można odczytać wersji wymaganej do sprawdzenia «{required}».";
            return ModDependencyCheckStatus.Unknown;
        }

        var comparison = CompareVersionConstraint(actual, required, kind);
        if (comparison is null)
        {
            reason = $"Nie można bezpiecznie zinterpretować ograniczenia «{required}».";
            return ModDependencyCheckStatus.Unknown;
        }

        reason = comparison.Value
            ? $"Wersja {actual} spełnia ograniczenie {required}."
            : $"Wersja {actual} nie spełnia ograniczenia {required}.";
        return comparison.Value
            ? ModDependencyCheckStatus.Satisfied
            : ModDependencyCheckStatus.VersionMismatch;
    }

    private static bool? CompareVersionConstraint(
        string actual,
        string required,
        ModDependencyVersionConstraintKind kind)
    {
        var normalizedActual = actual.Trim();
        var normalizedRequired = required.Trim();
        if (kind is ModDependencyVersionConstraintKind.Unknown)
        {
            return normalizedActual.Equals(normalizedRequired, StringComparison.OrdinalIgnoreCase)
                ? true
                : null;
        }

        if (kind is ModDependencyVersionConstraintKind.Exact)
        {
            if (TryParseVersion(normalizedActual, out var actualVersion)
                && TryParseVersion(normalizedRequired, out var exactVersion))
                return Compare(actualVersion, exactVersion) == 0;
            return normalizedActual.Equals(normalizedRequired, StringComparison.OrdinalIgnoreCase);
        }

        if (!TryParseVersion(normalizedActual, out var actualParts))
            return null;

        if (kind is ModDependencyVersionConstraintKind.Minimum)
        {
            var value = normalizedRequired.StartsWith(">=", StringComparison.Ordinal)
                ? normalizedRequired[2..].Trim()
                : normalizedRequired.StartsWith(">", StringComparison.Ordinal)
                    ? normalizedRequired[1..].Trim()
                    : normalizedRequired;
            if (!TryParseVersion(value, out var minimum))
                return null;
            var actualComparison = Compare(actualParts, minimum);
            return normalizedRequired.StartsWith(">", StringComparison.Ordinal)
                && !normalizedRequired.StartsWith(">=", StringComparison.Ordinal)
                ? actualComparison > 0
                : actualComparison >= 0;
        }

        return TryEvaluateRange(actualParts, normalizedRequired);
    }

    private static bool? TryEvaluateRange(VersionParts actual, string requirement)
    {
        if (requirement.StartsWith(">=", StringComparison.Ordinal)
            || requirement.StartsWith(">", StringComparison.Ordinal)
            || requirement.StartsWith("<=", StringComparison.Ordinal)
            || requirement.StartsWith("<", StringComparison.Ordinal))
        {
            var operatorLength = requirement.StartsWith(">=", StringComparison.Ordinal)
                || requirement.StartsWith("<=", StringComparison.Ordinal) ? 2 : 1;
            var versionText = requirement[operatorLength..].Trim();
            if (!TryParseVersion(versionText, out var bound))
                return null;
            var comparison = Compare(actual, bound);
            return requirement[..operatorLength] switch
            {
                ">=" => comparison >= 0,
                ">" => comparison > 0,
                "<=" => comparison <= 0,
                "<" => comparison < 0,
                _ => null
            };
        }

        if (requirement.Length < 3
            || requirement[0] is not ('[' or '(')
            || requirement[^1] is not (']' or ')'))
            return null;

        var bounds = requirement[1..^1].Split(',', 2);
        if (bounds.Length != 2)
            return null;
        var lower = bounds[0].Trim();
        var upper = bounds[1].Trim();
        if (lower.Length > 0)
        {
            if (!TryParseVersion(lower, out var lowerVersion))
                return null;
            var comparison = Compare(actual, lowerVersion);
            if (comparison < 0 || (comparison == 0 && requirement[0] == '('))
                return false;
        }
        if (upper.Length > 0)
        {
            if (!TryParseVersion(upper, out var upperVersion))
                return null;
            var comparison = Compare(actual, upperVersion);
            if (comparison > 0 || (comparison == 0 && requirement[^1] == ')'))
                return false;
        }
        return true;
    }

    private static void MarkContradictoryRequirements(List<ModDependencyCheckResult> results)
    {
        var groups = results
            .Select((result, index) => (result, index))
            .Where(item => item.result.Kind is ModDependencyKind.Required
                    or ModDependencyKind.Optional or ModDependencyKind.LoaderVersion
                && item.result.Status != ModDependencyCheckStatus.OptionalMissing
                && !string.IsNullOrWhiteSpace(item.result.TargetIdentifier)
                && !string.IsNullOrWhiteSpace(item.result.RequiredVersion))
            .GroupBy(item => (item.result.TargetKind, item.result.TargetIdentifier),
                new DependencyTargetComparer());

        foreach (var group in groups)
        {
            var constraints = group.ToArray();
            if (constraints.Length < 2
                || constraints.Any(item => !TryGetVersionBounds(
                    item.result.RequiredVersion!,
                    item.result.VersionConstraintKind,
                    out _)))
                continue;

            var bounds = constraints
                .Select(item =>
                {
                    TryGetVersionBounds(
                        item.result.RequiredVersion!,
                        item.result.VersionConstraintKind,
                        out var versionBounds);
                    return versionBounds;
                })
                .ToArray();
            var lower = bounds
                .Where(bound => bound.Lower is not null)
                .Aggregate((VersionParts?)null, (current, bound) =>
                    current is null || Compare(bound.Lower!, current) > 0
                        ? bound.Lower
                        : current);
            var upper = bounds
                .Where(bound => bound.Upper is not null)
                .Aggregate((VersionParts?)null, (current, bound) =>
                    current is null || Compare(bound.Upper!, current) < 0
                        ? bound.Upper
                        : current);
            if (lower is null || upper is null)
                continue;

            var comparison = Compare(lower, upper);
            var isContradictory = comparison > 0
                || (comparison == 0
                    && (bounds.Any(bound => bound.Lower is not null
                            && Compare(bound.Lower, lower) == 0
                            && !bound.LowerInclusive)
                        || bounds.Any(bound => bound.Upper is not null
                            && Compare(bound.Upper, upper) == 0
                            && !bound.UpperInclusive)));
            if (!isContradictory)
                continue;

            foreach (var item in constraints)
            {
                results[item.index] = item.result with
                {
                    Status = ModDependencyCheckStatus.VersionMismatch,
                    Reason = "Deklaracje zawierają wzajemnie sprzeczne wymagania wersji.",
                    IsProblem = true
                };
            }
        }
    }

    private sealed class DependencyTargetComparer :
        IEqualityComparer<(ModDependencyTargetKind TargetKind, string? TargetIdentifier)>
    {
        public bool Equals(
            (ModDependencyTargetKind TargetKind, string? TargetIdentifier) left,
            (ModDependencyTargetKind TargetKind, string? TargetIdentifier) right) =>
            left.TargetKind == right.TargetKind
            && StringComparer.OrdinalIgnoreCase.Equals(left.TargetIdentifier, right.TargetIdentifier);

        public int GetHashCode((ModDependencyTargetKind TargetKind, string? TargetIdentifier) value) =>
            HashCode.Combine(value.TargetKind, StringComparer.OrdinalIgnoreCase.GetHashCode(
                value.TargetIdentifier ?? string.Empty));
    }

    private static bool TryGetVersionBounds(
        string requirement,
        ModDependencyVersionConstraintKind kind,
        out VersionBounds bounds)
    {
        if (kind is ModDependencyVersionConstraintKind.Exact)
        {
            if (TryParseVersion(requirement, out var exact))
            {
                bounds = new VersionBounds(exact, true, exact, true);
                return true;
            }
            bounds = new VersionBounds(null, false, null, false);
            return false;
        }

        if (kind is ModDependencyVersionConstraintKind.Minimum)
        {
            var inclusive = !requirement.StartsWith(">", StringComparison.Ordinal)
                || requirement.StartsWith(">=", StringComparison.Ordinal);
            var value = requirement.StartsWith(">=", StringComparison.Ordinal)
                ? requirement[2..].Trim()
                : requirement.StartsWith(">", StringComparison.Ordinal)
                    ? requirement[1..].Trim()
                    : requirement.Trim();
            var parsed = TryParseVersion(value, out var minimum);
            bounds = new VersionBounds(parsed ? minimum : null, inclusive, null, false);
            return parsed;
        }

        if (kind is ModDependencyVersionConstraintKind.Range
            && requirement.StartsWith(">=", StringComparison.Ordinal))
        {
            var parsed = TryParseVersion(requirement[2..].Trim(), out var minimum);
            bounds = new VersionBounds(parsed ? minimum : null, true, null, false);
            return parsed;
        }

        if (kind is ModDependencyVersionConstraintKind.Range
            && (requirement.StartsWith(">", StringComparison.Ordinal)
                || requirement.StartsWith("<", StringComparison.Ordinal)))
        {
            var operatorLength = requirement.StartsWith(">=", StringComparison.Ordinal)
                || requirement.StartsWith("<=", StringComparison.Ordinal) ? 2 : 1;
            var parsed = TryParseVersion(requirement[operatorLength..].Trim(), out var endpoint);
            var isLower = requirement[0] == '>';
            var inclusive = requirement.Length > 1 && requirement[1] == '=';
            bounds = new VersionBounds(
                isLower && parsed ? endpoint : null,
                inclusive,
                !isLower && parsed ? endpoint : null,
                inclusive);
            return parsed;
        }

        if (kind is ModDependencyVersionConstraintKind.Range
            && requirement.Length >= 3
            && requirement[0] is '[' or '('
            && requirement[^1] is ']' or ')')
        {
            var endpoints = requirement[1..^1].Split(',', 2);
            if (endpoints.Length == 2)
            {
                var lowerText = endpoints[0].Trim();
                var upperText = endpoints[1].Trim();
                var lowerParsed = lowerText.Length == 0
                    || TryParseVersion(lowerText, out _);
                var upperParsed = upperText.Length == 0
                    || TryParseVersion(upperText, out _);
                if (lowerParsed && upperParsed)
                {
                    VersionParts? lower = null;
                    VersionParts? upper = null;
                    if (lowerText.Length > 0)
                    {
                        TryParseVersion(lowerText, out var lowerVersion);
                        lower = lowerVersion;
                    }
                    if (upperText.Length > 0)
                    {
                        TryParseVersion(upperText, out var upperVersion);
                        upper = upperVersion;
                    }
                    bounds = new VersionBounds(
                        lower,
                        requirement[0] == '[',
                        upper,
                        requirement[^1] == ']');
                    return true;
                }
            }
        }

        bounds = new VersionBounds(null, false, null, false);
        return false;
    }

    private static bool TryParseVersion(string value, out VersionParts version)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];
        var parts = trimmed.Split('.');
        if (parts.Length is < 1 or > 4)
        {
            version = new VersionParts([]);
            return false;
        }

        var numbers = new int[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            if (!int.TryParse(parts[index], out numbers[index]) || numbers[index] < 0)
            {
                version = new VersionParts([]);
                return false;
            }
        }
        version = new VersionParts(numbers);
        return true;
    }

    private static int Compare(VersionParts left, VersionParts right)
    {
        for (var index = 0; index < Math.Max(left.Values.Length, right.Values.Length); index++)
        {
            var leftPart = index < left.Values.Length ? left.Values[index] : 0;
            var rightPart = index < right.Values.Length ? right.Values[index] : 0;
            if (leftPart != rightPart)
                return leftPart.CompareTo(rightPart);
        }
        return 0;
    }
}
