using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;

namespace Relay.Infrastructure.Storage;

public sealed class ModConflictCheckService(
    AppDataPaths paths,
    IModRepository modRepository,
    IModLibraryService modLibrary,
    IModConflictService conflictService,
    IModDependencyGraphRepository? dependencyGraph = null,
    IDiagnosticsService? diagnostics = null,
    IOperationLogger? logger = null) : IModConflictCheckService
{
    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public async Task<ModConflictCheckRecord> CheckAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default)
    {
        return await DiagnosticsPerformanceTracker.MeasureAsync(
            diagnostics,
            logger,
            "WALKI",
            "CHECK",
            game,
            () => CheckCoreAsync(game, mods, persistResult: true, cancellationToken),
            cancellationToken);
    }

    public async Task<ModConflictCheckRecord> CheckCurrentContentWithoutPersistingAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default)
    {
        return await DiagnosticsPerformanceTracker.MeasureAsync(
            diagnostics,
            logger,
            "WALKI",
            "CHECK planned current content",
            game,
            () => CheckCoreAsync(game, mods, persistResult: false, cancellationToken),
            cancellationToken);
    }

    private async Task<ModConflictCheckRecord> CheckCoreAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        bool persistResult,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (mods.Any(mod => mod.GameId != game.Id))
            throw new ArgumentException("Konflikt CHECK wymaga modów jednej gry.", nameof(mods));

        ModConflictSnapshot snapshot;
        var projectedActivityIds = new HashSet<Guid>();
        if (persistResult)
        {
            snapshot = await conflictService.RefreshAsync(game.Id, cancellationToken);
        }
        else
        {
            var preview = await conflictService.RefreshWithoutPersistingAsync(game.Id, cancellationToken);
            snapshot = preview.Snapshot;
            if (mods.Count != preview.Activity.Count
                || mods.Select(mod => mod.Id).Distinct().Count() != mods.Count
                || mods.Any(mod => !preview.Activity.ContainsKey(mod.Id)))
            {
                throw new InvalidOperationException("Lista modów zmieniła się przed podglądem konfliktów.");
            }
            projectedActivityIds.UnionWith(mods
                .Where(mod => preview.Activity[mod.Id]
                    != mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                .Select(mod => mod.Id));
        }
        var activeIds = mods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .Select(mod => mod.Id)
            .ToHashSet();

        var findings = snapshot.Edges
            .Where(edge =>
                edge.ModIds.Count > 1
                && edge.ModIds.Any(activeIds.Contains)
                && edge.State is ModConflictState.FileConflict
                    or ModConflictState.SharedFile
                    or ModConflictState.PotentialConflict
                    or ModConflictState.DeclaredConflict
                    or ModConflictState.Unknown
                    or ModConflictState.NotAnalyzed)
            .Select(edge =>
            {
                var projected = edge.ModIds.Any(projectedActivityIds.Contains);
                var activeOwners = edge.ModIds.Count(activeIds.Contains);
                return new ModConflictCheckFinding
                {
                    EdgeId = edge.Id,
                    ModIds = edge.ModIds,
                    State = projected ? ModConflictState.Unknown : edge.State,
                    Reason = projected
                        ? "Nie można potwierdzić konfliktu dla planowanego stanu aktywności."
                        : edge.Reason,
                    ProblemPaths = edge.ProblemPaths,
                    Severity = projected ? ModConflictSeverity.Unknown : edge.Severity,
                    Confidence = projected ? ModConflictConfidence.Low : edge.Confidence,
                    Source = edge.Source,
                    Evidence = projected
                        ? edge.Evidence.Append("Indeks opisuje bieżące wdrożenia, a nie planowaną konfigurację.").ToArray()
                        : edge.Evidence,
                    Scope = projected
                        ? activeOwners == edge.ModIds.Count ? ModConflictScope.Current : ModConflictScope.Mixed
                        : edge.Scope,
                    IsActiveConflict = !projected
                        && activeOwners > 1
                        && edge.Scope != ModConflictScope.Potential
                        && edge.State is ModConflictState.FileConflict
                            or ModConflictState.PotentialConflict
                            or ModConflictState.DeclaredConflict
                };
            })
            .Where(finding => finding.State is not ModConflictState.SharedFile)
            .OrderBy(finding => finding.EdgeId)
            .ToArray();

        var status = findings.Any(finding =>
            finding.State is ModConflictState.FileConflict
                or ModConflictState.DeclaredConflict
                && finding.IsActiveConflict)
            ? ModConflictCheckStatus.Confirmed
            : findings.Any(finding =>
                finding.State is ModConflictState.PotentialConflict
                    or ModConflictState.Unknown
                    or ModConflictState.NotAnalyzed)
                ? ModConflictCheckStatus.Potential
                : ModConflictCheckStatus.Clean;

        var snapshotText = JsonSerializer.Serialize(new
        {
            gameId = game.Id,
            modIds = mods.Select(mod => mod.Id).Order().ToArray(),
            activeIds = activeIds.Order().ToArray(),
            edgeIds = snapshot.Edges.Select(edge => edge.Id).Order().ToArray()
        });
        var snapshotHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(snapshotText))).ToLowerInvariant();

        var record = new ModConflictCheckRecord
        {
            GameId = game.Id,
            Status = status,
            Findings = findings,
            CheckedAt = DateTimeOffset.UtcNow,
            Snapshot = snapshotHash
        };
        if (persistResult)
            await PersistAsync(record, cancellationToken);
        return record;
    }

    public async Task<ModConflictResolutionPlan> CreateResolutionPlanAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyCollection<Guid>? candidateKeepModIds = null,
        CancellationToken cancellationToken = default)
    {
        var check = await CheckAsync(game, mods, cancellationToken);
        var activeMods = mods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var conflictIds = check.Findings
            .Where(finding => finding.IsActiveConflict)
            .SelectMany(finding => finding.ModIds)
            .Distinct()
            .ToHashSet();
        var candidates = candidateKeepModIds is null
            ? activeMods.Where(mod => conflictIds.Contains(mod.Id)).ToArray()
            : activeMods.Where(mod =>
                conflictIds.Contains(mod.Id)
                && candidateKeepModIds.Contains(mod.Id)).ToArray();
        if (candidates.Length == 0)
        {
            return new ModConflictResolutionPlan
            {
                GameId = game.Id,
                KeepModId = Guid.Empty,
                Warnings =
                [
                    "Brak wiarygodnych danych do rekomendacji pozostawienia moda."
                ],
                RequiresUserConfirmation = false
            };
        }

        if (dependencyGraph is null)
            throw new InvalidOperationException("Nie można ocenić konfliktu bez grafu wymagań modów.");
        var graph = await new ModDependencyGraphService(dependencyGraph)
            .GetGraphForPlannedModsAsync(game.Id, mods, cancellationToken);
        var activeIds = activeMods.Select(mod => mod.Id).ToHashSet();
        var dependencyEvidenceComplete = await HasCurrentDependencyEvidenceAsync(graph, activeMods, cancellationToken);
        var incoming = GetRequiredDependentsByTarget(graph);
        var recommendations = new List<ModConflictRecommendation>();
        foreach (var mod in candidates)
        {
            var confirmed = check.Findings.Count(finding =>
                finding.ModIds.Contains(mod.Id)
                && finding.IsActiveConflict
                && finding.State is ModConflictState.FileConflict
                    or ModConflictState.DeclaredConflict);
            var potential = check.Findings.Count(finding =>
                finding.ModIds.Contains(mod.Id)
                && finding.State is ModConflictState.PotentialConflict
                    or ModConflictState.Unknown);
            var dependentCount = GetActiveDependents(incoming, mod.Id, activeIds, cancellationToken).Count;
            var noKnownVersion = string.IsNullOrWhiteSpace(mod.Identity?.Version)
                && string.IsNullOrWhiteSpace(mod.Version);
            var reason = dependencyEvidenceComplete
                ? BuildRecommendationReason(mod, confirmed, potential, dependentCount, noKnownVersion)
                : "Nie można potwierdzić aktualnych, kompletnych danych o wymaganiach modów.";
            recommendations.Add(new ModConflictRecommendation
            {
                ModId = mod.Id,
                ModName = mod.Name,
                Version = mod.Identity?.Version ?? mod.Version,
                IsRecommended = false,
                Reason = reason,
                DependentActiveModCount = dependentCount,
                ConfirmedConflictCount = confirmed,
                PotentialConflictCount = potential
            });
        }

        var ranked = recommendations
            .Select((recommendation, index) => new
            {
                Recommendation = recommendation,
                Mod = candidates[index],
                Score = recommendation.DependentActiveModCount * 3
                    - recommendation.ConfirmedConflictCount * 5
                    - recommendation.PotentialConflictCount
                    + (!string.IsNullOrWhiteSpace(recommendation.Version) ? 1 : 0)
            })
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Mod.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ranked.Length > 0)
        {
            var recommended = ranked[0];
            var enoughEvidence = dependencyEvidenceComplete
                && recommended.Mod.Identity is not null
                && recommended.Recommendation.ConfirmedConflictCount > 0
                && !string.IsNullOrWhiteSpace(recommended.Mod.Identity.MetadataSource)
                && (!string.IsNullOrWhiteSpace(recommended.Mod.Identity.Version)
                    || !string.IsNullOrWhiteSpace(recommended.Mod.Version))
                    && recommended.Mod.Identity.Confidence != ModIdentityConfidence.Unknown;
            recommendations = recommendations
                .Select(item => item with
                {
                    IsRecommended = enoughEvidence && item.ModId == recommended.Mod.Id
                })
                .ToList();
        }

        var recommendedItem = recommendations.FirstOrDefault(item => item.IsRecommended);
        if (recommendedItem is null)
        {
            return new ModConflictResolutionPlan
            {
                GameId = game.Id,
                KeepModId = Guid.Empty,
                Recommendations = recommendations,
                Warnings =
                [
                    "Brak wiarygodnych danych do rekomendacji; nie wybrano moda automatycznie."
                ],
                RequiresUserConfirmation = false
            };
        }
        var keepId = recommendedItem.ModId;
        var candidateIds = candidates.Select(mod => mod.Id).ToHashSet();
        var disableIds = check.Findings
            .Where(finding => finding.IsActiveConflict
                && finding.ModIds.Contains(keepId)
                && finding.State is ModConflictState.FileConflict or ModConflictState.DeclaredConflict)
            .SelectMany(finding => finding.ModIds)
            .Where(id => id != keepId && candidateIds.Contains(id))
            .Distinct()
            .ToArray();
        return new ModConflictResolutionPlan
        {
            GameId = game.Id,
            KeepModId = keepId,
            DisableModIds = disableIds,
            RemainingConflictModIds =
                check.Findings
                    .Where(finding =>
                        finding.ModIds.Contains(keepId)
                        && finding.State is ModConflictState.PotentialConflict
                            or ModConflictState.Unknown)
                    .SelectMany(finding => finding.ModIds)
                    .Where(id => id != keepId)
                    .Distinct()
                    .ToArray(),
            Recommendations = recommendations,
            Warnings =
            [
                "Upewnij się, że wyłączenie modów nie narusza wymaganych zależności."
            ],
            RequiresUserConfirmation = disableIds.Length > 0
        };
    }

    public async Task<ModConflictApplyResult> ApplyResolutionAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModConflictResolutionPlan plan,
        CancellationToken cancellationToken = default)
    {
        if (!plan.RequiresUserConfirmation)
            throw new InvalidOperationException("Plan konfliktu wymaga decyzji użytkownika.");
        if (plan.KeepModId == Guid.Empty)
            throw new InvalidOperationException("Nie wybrano moda pozostawionego aktywnym.");
        if (plan.GameId != game.Id || mods.Any(mod => mod.GameId != game.Id))
            throw new InvalidOperationException("Plan konfliktu nie dotyczy wybranej gry.");
        if (dependencyGraph is null)
            throw new InvalidOperationException("Nie można ocenić konfliktu bez grafu wymagań modów.");

        var prior = mods.ToDictionary(mod => mod.Id);
        var activeMods = mods.Where(mod =>
            mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)).ToArray();
        var activeIds = activeMods.Select(mod => mod.Id).ToHashSet();
        var selectedIds = plan.DisableModIds.ToHashSet();
        if (!activeIds.Contains(plan.KeepModId)
            || selectedIds.Contains(plan.KeepModId)
            || selectedIds.Count == 0
            || selectedIds.Count != plan.DisableModIds.Count
            || selectedIds.Any(id => !activeIds.Contains(id)))
        {
            throw new InvalidOperationException("Plan konfliktu zawiera nieaktualny lub nieprawidłowy stan modów.");
        }

        var savedSnapshot = await dependencyGraph.GetDependencyGraphSnapshotAsync(game.Id, cancellationToken);
        if (!MatchesSavedMods(game.Id, mods, savedSnapshot.Mods))
            return StaleResolutionResult();
        var graph = ModDependencyGraphService.BuildGraph(savedSnapshot, cancellationToken);
        if (!await HasCurrentDependencyEvidenceAsync(graph, activeMods, cancellationToken))
        {
            return new ModConflictApplyResult
            {
                Applied = false,
                Verified = false,
                Errors = ["Nie można bezpiecznie wyłączyć modów: dane o wymaganiach są niepełne lub nieaktualne."]
            };
        }
        var incoming = GetRequiredDependentsByTarget(graph);
        var currentConflicts = await CheckAsync(game, mods, cancellationToken);
        var selectedConflictIds = currentConflicts.Findings
            .Where(finding => finding.IsActiveConflict
                && finding.ModIds.Contains(plan.KeepModId)
                && finding.State is ModConflictState.FileConflict or ModConflictState.DeclaredConflict)
            .SelectMany(finding => finding.ModIds)
            .Where(selectedIds.Contains)
            .ToHashSet();
        var allowedIds = selectedConflictIds.ToHashSet();
        foreach (var conflictId in selectedConflictIds)
            allowedIds.UnionWith(GetActiveDependents(incoming, conflictId, activeIds, cancellationToken));
        if (selectedConflictIds.Count == 0 || selectedIds.Any(id => !allowedIds.Contains(id)))
        {
            return new ModConflictApplyResult
            {
                Applied = false,
                Verified = false,
                Errors = ["Plan obejmuje mody bez potwierdzonego konfliktu z wybranym modem ani wymaganego powiązania z takim konfliktem."]
            };
        }

        var dependentsByTarget = selectedIds.ToDictionary(
            id => id,
            id => GetActiveDependents(incoming, id, activeIds, cancellationToken));
        var unselectedDependents = dependentsByTarget.Values
            .SelectMany(ids => ids)
            .Where(id => !selectedIds.Contains(id))
            .Distinct()
            .Select(id => prior[id].Name)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (unselectedDependents.Length > 0)
        {
            return new ModConflictApplyResult
            {
                Applied = false,
                Verified = false,
                Errors = [$"Nie można wyłączyć wybranych modów: wymagają ich aktywne mody {string.Join(", ", unselectedDependents)}."]
            };
        }

        var currentSnapshot = await dependencyGraph.GetDependencyGraphSnapshotAsync(game.Id, cancellationToken);
        if (!string.Equals(
                SerializeGraphSnapshot(savedSnapshot), SerializeGraphSnapshot(currentSnapshot),
                StringComparison.Ordinal))
            return StaleResolutionResult();

        var orderedIds = plan.DisableModIds
            .OrderBy(id => dependentsByTarget[id].Count(selectedIds.Contains))
            .ToArray();
        var disabled = new List<Guid>();
        var errors = new List<string>();
        Mod? pendingMod = null;
        try
        {
            foreach (var modId in orderedIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mod = prior[modId];
                pendingMod = mod;
                var result = await modLibrary.DisableAsync(mod, cancellationToken);
                pendingMod = null;
                if (!result.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Nie udało się potwierdzić wyłączenia moda {mod.Name}: {result.ErrorMessage ?? result.Status}.");
                    await modRepository.UpsertAsync(WithOperationResult(mod, result), CancellationToken.None);
                    break;
                }
                disabled.Add(modId);
                await modRepository.UpsertAsync(WithOperationResult(mod, result), cancellationToken);
            }
        }
        catch (Exception exception)
        {
            errors.Add($"Nie udało się zastosować rozwiązania konfliktu: {exception.Message}");
            if (pendingMod is not null)
            {
                try
                {
                    await modRepository.UpsertAsync(pendingMod with
                    {
                        Status = "OSTRZEŻENIE",
                        ErrorMessage = "Nie potwierdzono stanu plików po przerwanym wyłączaniu: " + exception.Message
                    }, CancellationToken.None);
                }
                catch (Exception persistenceException)
                {
                    errors.Add($"Nie udało się zapisać niepewnego stanu moda {pendingMod.Name}: {persistenceException.Message}");
                }
            }
        }

        if (errors.Count == 0)
        {
            try
            {
                var updatedMods = await modRepository.GetByGameAsync(game.Id, cancellationToken);
                var after = await CheckAsync(game, updatedMods, cancellationToken);
                var remainingConfirmed = after.Findings.Any(finding =>
                    finding.IsActiveConflict
                    && finding.State is ModConflictState.FileConflict
                        or ModConflictState.DeclaredConflict);
                var activeAfterIds = updatedMods.Where(mod =>
                        mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    .Select(mod => mod.Id)
                    .ToHashSet();
                var remainingUncertain = after.Findings.Any(finding =>
                    finding.ModIds.Count(activeAfterIds.Contains) > 1
                    && finding.State is ModConflictState.PotentialConflict
                        or ModConflictState.Unknown
                        or ModConflictState.NotAnalyzed);
                return new ModConflictApplyResult
                {
                    Applied = true,
                    Verified = !remainingConfirmed && !remainingUncertain,
                    DisabledModIds = disabled,
                    Errors = remainingConfirmed
                        ? ["Po zastosowaniu rozwiązania nadal występują potwierdzone konflikty aktywnych modów."]
                        : remainingUncertain
                            ? ["Po zastosowaniu rozwiązania pozostają niepewne wyniki konfliktów aktywnych modów."]
                            : []
                };
            }
            catch (Exception exception)
            {
                errors.Add($"Nie udało się zweryfikować rozwiązania konfliktu: {exception.Message}");
            }
        }

        var notRestored = new List<Guid>(disabled);
        for (var index = disabled.Count - 1; index >= 0; index--)
        {
            var mod = prior[disabled[index]];
            try
            {
                var restored = await modLibrary.InstallAsync(mod, game.InstallPath, null, CancellationToken.None);
                await modRepository.UpsertAsync(WithOperationResult(mod, restored), CancellationToken.None);
                if (restored.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    notRestored.Remove(mod.Id);
                else
                    errors.Add($"Nie udało się przywrócić moda {mod.Name}: {restored.ErrorMessage ?? restored.Status}.");
            }
            catch (Exception exception)
            {
                errors.Add($"Nie udało się przywrócić moda {mod.Name}: {exception.Message}");
            }
        }
        return new ModConflictApplyResult
        {
            Applied = false,
            Verified = false,
            DisabledModIds = notRestored,
            Errors = errors
        };
    }

    private static Mod WithOperationResult(Mod mod, ModImportResult result) => mod with
    {
        Status = result.Status,
        CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
        BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
        DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
        DeploymentMethod = result.DeploymentMethod,
        ErrorMessage = result.ErrorMessage
    };

    private static bool MatchesSavedMods(Guid gameId, IReadOnlyList<Mod> mods, IReadOnlyList<Mod> savedMods)
    {
        if (savedMods.Count != mods.Count
            || savedMods.Any(mod => mod.GameId != gameId)
            || savedMods.Select(mod => mod.Id).Distinct().Count() != savedMods.Count)
            return false;
        var savedById = savedMods.ToDictionary(mod => mod.Id);
        return mods.All(mod => savedById.TryGetValue(mod.Id, out var saved)
            && string.Equals(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(mod), StringComparison.Ordinal));
    }

    private static string SerializeGraphSnapshot(ModDependencyGraphSnapshot snapshot) =>
        JsonSerializer.Serialize(new
        {
            snapshot.GameId,
            Mods = snapshot.Mods.Select(mod => JsonSerializer.Serialize(mod)).Order(StringComparer.Ordinal),
            Sources = snapshot.Sources.Select(source => JsonSerializer.Serialize(source)).Order(StringComparer.Ordinal),
            Declarations = snapshot.Declarations.Select(declaration => JsonSerializer.Serialize(declaration)).Order(StringComparer.Ordinal),
            ConnectSources = snapshot.ConnectSources.Select(source => JsonSerializer.Serialize(source)).Order(StringComparer.Ordinal)
        });

    private static ModConflictApplyResult StaleResolutionResult() => new()
    {
        Applied = false,
        Verified = false,
        Errors = ["Stan zapisanych modów lub grafu zmienił się przed zastosowaniem rozwiązania konfliktu. Uruchom ponownie CHECK."]
    };

    private async Task PersistAsync(
        ModConflictCheckRecord record,
        CancellationToken cancellationToken)
    {
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModConflictCheckResults
                (GameId, Status, ResultJson, CheckedAt, Snapshot)
            VALUES
                ($gameId, $status, $resultJson, $checkedAt, $snapshot)
            ON CONFLICT(GameId) DO UPDATE SET
                Status = excluded.Status,
                ResultJson = excluded.ResultJson,
                CheckedAt = excluded.CheckedAt,
                Snapshot = excluded.Snapshot;
            """;
        command.Parameters.AddWithValue("$gameId", record.GameId.ToString("D"));
        command.Parameters.AddWithValue("$status", record.Status.ToString());
        command.Parameters.AddWithValue("$resultJson", JsonSerializer.Serialize(record));
        command.Parameters.AddWithValue("$checkedAt", record.CheckedAt.ToString("O"));
        command.Parameters.AddWithValue("$snapshot", record.Snapshot);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<bool> HasCurrentDependencyEvidenceAsync(
        ModDependencyGraph graph,
        IReadOnlyList<Mod> activeMods,
        CancellationToken cancellationToken)
    {
        var activeIds = activeMods.Select(mod => mod.Id).ToHashSet();
        var sourcesByMod = graph.Sources
            .GroupBy(source => source.SourceModId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        if (activeMods.Any(mod =>
                mod.Identity is null
                || string.IsNullOrWhiteSpace(mod.Identity.ContentSha256)
                || !sourcesByMod.TryGetValue(mod.Id, out var sources)
                || sources.Length != 1
                || !sources[0].Status.IsConclusive()
                || !string.Equals(sources[0].ContentSha256, mod.Identity.ContentSha256, StringComparison.OrdinalIgnoreCase))
            || graph.Edges.Any(edge =>
                activeIds.Contains(edge.SourceModId)
                && edge.Kind == ModDependencyKind.Required
                && !edge.IsBundledInPackage
                && edge.TargetKind is ModDependencyTargetKind.Mod or ModDependencyTargetKind.Package
                    or ModDependencyTargetKind.Assembly or ModDependencyTargetKind.Library
                && (edge.IsTargetAmbiguous
                    || edge.TargetRelayModId is null
                    || edge.Confidence != ModIdentityConfidence.Confirmed)))
        {
            return false;
        }
        foreach (var mod in activeMods)
        {
            if (!await ModIdentityAnalyzer.IsContentCurrentAsync(mod, cancellationToken))
                return false;
        }
        return true;
    }

    private static IReadOnlyDictionary<Guid, Guid[]> GetRequiredDependentsByTarget(ModDependencyGraph graph) =>
        graph.Edges
            .Where(edge => edge.Kind == ModDependencyKind.Required
                && edge.TargetRelayModId.HasValue
                && !edge.IsTargetAmbiguous
                && !edge.IsBundledInPackage
                && edge.Confidence == ModIdentityConfidence.Confirmed)
            .GroupBy(edge => edge.TargetRelayModId!.Value)
            .ToDictionary(group => group.Key, group => group.Select(edge => edge.SourceModId).Distinct().ToArray());

    private static HashSet<Guid> GetActiveDependents(
        IReadOnlyDictionary<Guid, Guid[]> incoming,
        Guid modId,
        IReadOnlySet<Guid> activeIds,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid> { modId };
        var queue = new Queue<Guid>();
        queue.Enqueue(modId);
        while (queue.TryDequeue(out var target))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!incoming.TryGetValue(target, out var dependents))
                continue;
            foreach (var dependent in dependents)
            {
                if (visited.Add(dependent))
                    queue.Enqueue(dependent);
            }
        }
        visited.Remove(modId);
        visited.IntersectWith(activeIds);
        return visited;
    }

    private static string BuildRecommendationReason(
        Mod mod,
        int confirmed,
        int potential,
        int dependentCount,
        bool noKnownVersion)
    {
        if (noKnownVersion)
            return "Nie rekomendowano bez wiarygodnej wersji, gdyż nie ma wystarczających danych.";
        if (dependentCount > 0)
            return $"{dependentCount} aktywnych modów zależy od tego komponentu.";
        if (confirmed > 0)
            return $"Wykryto mniej potwierdzonych konfliktów: {confirmed}.";
        if (potential > 0)
            return "Rekomendacja oparta wyłącznie na potencjalnych konfliktach.";
        return "Brak wystarczających danych funkcjonalnych do jednoznacznej rekomendacji.";
    }
}
