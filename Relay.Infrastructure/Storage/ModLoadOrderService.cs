using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class ModLoadOrderService(
    AppDataPaths paths,
    IModRepository modsRepository,
    IModDependencyGraphService graphService,
    IModLoadOrderRepository orderRepository) : IModLoadOrderService
{
    private sealed record SortNode(Guid Id, string Name);

    private sealed record LoadConstraint(
        Guid BeforeModId,
        Guid AfterModId,
        Guid DeclaringModId,
        ModLoadOrderConstraintKind Kind,
        string Source,
        string RawDeclaration,
        ModIdentityConfidence Confidence);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ModLoadOrderRecord> RefreshAsync(
        Game game,
        CancellationToken cancellationToken = default,
        IReadOnlySet<Guid>? staleIdentityModIds = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (game.Id == Guid.Empty)
            throw new ArgumentException("Id gry nie może być pusty.", nameof(game));

        var mods = await modsRepository.GetByGameAsync(game.Id, cancellationToken);
        if (mods.Any(mod => mod.GameId != game.Id))
            throw new InvalidOperationException("Repozytorium zwróciło mody innej gry.");
        var snapshot = await CaptureSnapshotAsync(game, mods, cancellationToken);
        var graph = await graphService.GetGraphAsync(game.Id, cancellationToken);
        var record = await Task.Run(
            () => Evaluate(game, mods, graph, snapshot, staleIdentityModIds, cancellationToken),
            cancellationToken);

        var currentMods = await modsRepository.GetByGameAsync(game.Id, cancellationToken);
        var currentSnapshot = await CaptureSnapshotAsync(game, currentMods, cancellationToken);
        if (!string.Equals(snapshot, currentSnapshot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Dane gry lub modów zmieniły się podczas obliczania kolejności ładowania.");
        }

        await orderRepository.SaveAsync(game, mods, record, cancellationToken);
        return record;
    }

    public Task<ModLoadOrderRecord?> GetAsync(
        Guid gameId,
        CancellationToken cancellationToken = default) =>
        orderRepository.GetAsync(gameId, cancellationToken);

    public async Task<ModLoadOrderRecord> EvaluatePlannedAsync(
        Game game,
        IReadOnlyList<Mod> plannedMods,
        CancellationToken cancellationToken = default,
        IReadOnlySet<Guid>? staleIdentityModIds = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(plannedMods);
        if (game.Id == Guid.Empty)
            throw new ArgumentException("Id gry nie może być pusty.", nameof(game));
        if (plannedMods.Any(mod => mod.GameId != game.Id))
            throw new InvalidOperationException("Docelowa konfiguracja zawiera mody innej gry.");

        var persistedMods = await modsRepository.GetByGameAsync(game.Id, cancellationToken);
        if (!PlannedModSetValidator.MatchesPersistedSnapshot(game.Id, persistedMods, plannedMods))
        {
            throw new InvalidOperationException("Dane modów zmieniły się przed planowanym SORT.");
        }

        var snapshot = await CaptureSnapshotAsync(game, persistedMods, cancellationToken);
        var graph = await graphService.GetGraphForPlannedModsAsync(
            game.Id,
            plannedMods,
            cancellationToken);
        var result = await Task.Run(
            () => Evaluate(
                game,
                plannedMods,
                graph,
                snapshot,
                staleIdentityModIds,
                cancellationToken),
            cancellationToken);
        var currentSnapshot = await CaptureSnapshotAsync(game, persistedMods, cancellationToken);
        if (!string.Equals(snapshot, currentSnapshot, StringComparison.Ordinal))
            throw new InvalidOperationException("Dane gry lub modów zmieniły się podczas planowanego SORT.");
        return result;
    }

    private static ModLoadOrderRecord Evaluate(
        Game game,
        IReadOnlyList<Mod> mods,
        ModDependencyGraph graph,
        string snapshot,
        IReadOnlySet<Guid>? staleIdentityModIds,
        CancellationToken cancellationToken)
    {
        var activeMods = mods
            .Where(IsActive)
            .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(mod => mod.Id)
            .ToArray();
        var activeIds = activeMods.Select(mod => mod.Id).ToHashSet();
        var modsById = mods.ToDictionary(mod => mod.Id);
        var engine = ResolveEngine(game.EngineName);
        var constraints = new List<LoadConstraint>();
        var issues = new List<ModLoadOrderIssue>();

        var sourceStatus = graph.Sources.ToDictionary(source => source.SourceModId);
        var incompleteSources = activeMods.Where(mod =>
                staleIdentityModIds?.Contains(mod.Id) == true
                || !(sourceStatus.GetValueOrDefault(mod.Id)?.Status.IsConclusive() ?? false))
            .Select(mod => mod.Id).ToHashSet();
        if (activeMods.Length == 0 || (activeMods.Length == 1
            && staleIdentityModIds?.Contains(activeMods[0].Id) != true
            && (!sourceStatus.TryGetValue(activeMods[0].Id, out var singleSource)
                || singleSource.Status.IsConclusive()
                || singleSource.Status is ModDependencyAnalysisStatus.NotAnalyzed
                    or ModDependencyAnalysisStatus.Unknown)
            && !graph.Edges.Any(edge => RequiresOrderingForSingleMod(edge, activeMods[0].Id))))
        {
            return CreateRecord(
                game.Id,
                engine,
                ModLoadOrderStatus.NotRequired,
                activeMods.Select(mod => mod.Id).ToArray(),
                [],
                constraints,
                issues,
                snapshot);
        }

        if (engine is not ("GE" or "UN"))
        {
            AddIssue(
                issues,
                ModLoadOrderIssueKind.CannotDetermine,
                activeIds,
                modsById,
                engine == "UE"
                    ? "Brak udokumentowanych reguł montowania pakietów lub loadera dla tego profilu UE; Relay nie może ustalić kolejności."
                    : "Nie rozpoznano reguł ładowania dla silnika tej gry.",
                "Zachowano kolejność rzeczywistą bez zmian; wymagane są reguły profilu lub loadera.");
            return CreateRecord(
                game.Id,
                engine,
                ModLoadOrderStatus.Undetermined,
                [],
                activeMods.Select(mod => mod.Id).ToArray(),
                constraints,
                issues,
                snapshot);
        }

        var unsupportedLoaderMods = activeMods.Where(mod => engine == "UN"
            && !string.IsNullOrWhiteSpace(mod.Identity?.RequiredModLoader)
            && ResolveLoaderFamily(mod, []) is null).Select(mod => mod.Id).ToHashSet();
        foreach (var source in activeMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (unsupportedLoaderMods.Contains(source.Id))
                continue;
            var analysisStatus = sourceStatus.GetValueOrDefault(source.Id)?.Status
                ?? ModDependencyAnalysisStatus.NotAnalyzed;
            if (!incompleteSources.Contains(source.Id))
            {
                continue;
            }

            AddIssue(
                issues,
                ModLoadOrderIssueKind.CannotDetermine,
                [source.Id],
                modsById,
                staleIdentityModIds?.Contains(source.Id) == true
                    ? $"{source.Name}: metadane są nieaktualne. Nie można potwierdzić wymagań kolejności."
                    : $"{source.Name}: {DescribeAnalysis(analysisStatus)} Nie można potwierdzić wszystkich wymagań kolejności.",
                "Relay zachował wyłącznie kolejność przewidywaną i nie zmienił plików ani konfiguracji loadera.");
        }

        foreach (var edge in graph.Edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!activeIds.Contains(edge.SourceModId)
                || unsupportedLoaderMods.Contains(edge.SourceModId)
                || incompleteSources.Contains(edge.SourceModId)
                || !IsOrderingEdge(edge)
                || !IsEngineDeclaration(engine, edge, modsById))
            {
                continue;
            }

            if (edge.Confidence == ModIdentityConfidence.Unknown || edge.IsTargetAmbiguous
                || (edge.TargetRelayModId is Guid targetModId
                    && staleIdentityModIds?.Contains(targetModId) == true))
            {
                AddIssue(
                    issues,
                    ModLoadOrderIssueKind.CannotDetermine,
                    [edge.SourceModId, edge.TargetRelayModId ?? Guid.Empty],
                    modsById,
                    $"{GetName(modsById, edge.SourceModId)}: niejednoznaczna lub niepotwierdzona deklaracja „{edge.RawDeclaration}” nie pozwala ustalić kolejności.",
                    "Nie zastosowano tej deklaracji do przewidywanej kolejności.");
                continue;
            }

            if (edge.IsBundledInPackage && edge.TargetRelayModId == edge.SourceModId)
                continue;

            if (edge.TargetRelayModId is not Guid targetId || !modsById.TryGetValue(targetId, out var target))
            {
                if (edge.Kind is ModDependencyKind.Required or ModDependencyKind.LoadAfter)
                    AddUnavailableRequiredIssue(edge, engine, modsById, issues);
                continue;
            }

            if (!activeIds.Contains(targetId))
            {
                if (edge.Kind is ModDependencyKind.Required or ModDependencyKind.LoadAfter)
                {
                    AddIssue(
                        issues,
                        edge.Confidence == ModIdentityConfidence.Confirmed
                            ? ModLoadOrderIssueKind.InvalidOrder
                            : ModLoadOrderIssueKind.CannotDetermine,
                        [edge.SourceModId, targetId],
                        modsById,
                        $"Wymagany cel „{target.Name}” dla moda „{GetName(modsById, edge.SourceModId)}” nie jest aktywny.",
                        "Nie można potwierdzić prawidłowej kolejności; zależności nie włączono automatycznie.");
                }
                continue;
            }

            var (before, after, constraintKind) = edge.Kind switch
            {
                ModDependencyKind.LoadBefore when edge.TargetMustLoadBefore =>
                    (targetId, edge.SourceModId, ModLoadOrderConstraintKind.LoadBefore),
                ModDependencyKind.LoadBefore =>
                    (edge.SourceModId, targetId, ModLoadOrderConstraintKind.LoadBefore),
                ModDependencyKind.LoadAfter =>
                    (targetId, edge.SourceModId, ModLoadOrderConstraintKind.LoadAfter),
                ModDependencyKind.Optional =>
                    (targetId, edge.SourceModId, ModLoadOrderConstraintKind.OptionalDependency),
                _ =>
                    (targetId, edge.SourceModId, ModLoadOrderConstraintKind.RequiredDependency)
            };
            constraints.Add(new LoadConstraint(
                before,
                after,
                edge.SourceModId,
                constraintKind,
                edge.Source,
                edge.RawDeclaration,
                edge.Confidence));
        }

        if (engine == "UN")
            AddMelonPriorities(activeMods, graph, modsById, incompleteSources, constraints, issues, cancellationToken);
        var distinctConstraints = constraints
            .Distinct()
            .OrderBy(item => item.BeforeModId)
            .ThenBy(item => item.AfterModId)
            .ThenBy(item => item.Kind)
            .ThenBy(item => item.Source, StringComparer.Ordinal)
            .ToArray();
        var confirmedConstraints = distinctConstraints
            .Where(constraint => constraint.Confidence == ModIdentityConfidence.Confirmed).ToArray();
        var confirmedCycles = FindCycles(activeIds, confirmedConstraints, cancellationToken);
        foreach (var cycle in confirmedCycles)
        {
            var cycleConstraints = confirmedConstraints
                .Where(constraint => cycle.Contains(constraint.BeforeModId)
                    && cycle.Contains(constraint.AfterModId))
                .ToArray();
            var isConflict = cycleConstraints.Any(constraint =>
                constraint.Kind is ModLoadOrderConstraintKind.LoadBefore
                    or ModLoadOrderConstraintKind.LoadAfter
                    or ModLoadOrderConstraintKind.LoaderPriority);
            AddIssue(
                issues,
                isConflict
                    ? ModLoadOrderIssueKind.ConflictingRequirements
                    : ModLoadOrderIssueKind.DependencyCycle,
                cycle,
                modsById,
                isConflict
                    ? $"Sprzeczne wymagania kolejności tworzą cykl między modami: {FormatNames(cycle, modsById)}."
                    : $"Wykryto cykliczną zależność między modami: {FormatNames(cycle, modsById)}.",
                "Nie zastosowano kolejności do loadera; sprawdź wymienione deklaracje.");
        }

        var ordered = TopologicalOrder(activeMods, distinctConstraints, cancellationToken);
        var orderedIds = ordered.Select(node => node.Id)
            .Where(id => !unsupportedLoaderMods.Contains(id)).ToArray();
        var unorderedIds = activeIds.Except(orderedIds).Order().ToArray();
        if (confirmedCycles.Count == 0
            && distinctConstraints.Length != confirmedConstraints.Length
            && unorderedIds.Any(id => !unsupportedLoaderMods.Contains(id)))
        {
            AddIssue(issues, ModLoadOrderIssueKind.CannotDetermine, unorderedIds, modsById,
                "Niepotwierdzone deklaracje uniemożliwiają wyznaczenie pełnej kolejności.",
                "Sprawdź deklaracje zależności wskazanych modów.");
        }
        var status = issues.Any(issue => issue.Kind == ModLoadOrderIssueKind.InvalidOrder)
            ? ModLoadOrderStatus.Invalid
            : issues.Any(issue => issue.Kind == ModLoadOrderIssueKind.ConflictingRequirements)
                ? ModLoadOrderStatus.Conflicting
                : issues.Any(issue => issue.Kind == ModLoadOrderIssueKind.DependencyCycle)
                    ? ModLoadOrderStatus.Cyclic
                    : unsupportedLoaderMods.Count > 0
                        ? ModLoadOrderStatus.Unsupported
                        : issues.Count > 0
                            ? ModLoadOrderStatus.Undetermined
                            : ModLoadOrderStatus.Ordered;

        return CreateRecord(
            game.Id,
            engine,
            status,
            orderedIds,
            unorderedIds,
            distinctConstraints,
            issues,
            snapshot);
    }

    private static void AddUnavailableRequiredIssue(
        ModDependencyGraphEdge edge,
        string engine,
        IReadOnlyDictionary<Guid, Mod> modsById,
        ICollection<ModLoadOrderIssue> issues)
    {
        var kind = edge.Confidence != ModIdentityConfidence.Confirmed || edge.IsTargetAmbiguous
            || edge.TargetKind is ModDependencyTargetKind.Assembly or ModDependencyTargetKind.Library
                ? ModLoadOrderIssueKind.CannotDetermine
                : ModLoadOrderIssueKind.InvalidOrder;
        AddIssue(
            issues,
            kind,
            [edge.SourceModId],
            modsById,
            kind == ModLoadOrderIssueKind.InvalidOrder
                ? $"Wymagana zależność „{edge.TargetIdentifier ?? edge.RawDeclaration}” moda „{GetName(modsById, edge.SourceModId)}” nie jest dostępna."
                : $"Nie można jednoznacznie powiązać wymagania „{edge.TargetIdentifier ?? edge.RawDeclaration}” z modem aktywnej gry {engine}.",
            "Nie pobrano ani nie włączono zależności; sprawdź ją ręcznie.");
    }

    private static void AddMelonPriorities(
        IReadOnlyList<Mod> activeMods,
        ModDependencyGraph graph,
        IReadOnlyDictionary<Guid, Mod> modsById,
        IReadOnlySet<Guid> incompleteSources,
        ICollection<LoadConstraint> constraints,
        ICollection<ModLoadOrderIssue> issues,
        CancellationToken cancellationToken)
    {
        var declarationsBySource = graph.Edges.ToLookup(edge => edge.SourceModId);
        var families = activeMods.Where(mod => !incompleteSources.Contains(mod.Id))
            .Select(mod => (Mod: mod, Family: ResolveLoaderFamily(mod, declarationsBySource[mod.Id])))
            .Where(item => item.Family is not null)
            .ToArray();
        if (families.Select(item => item.Family).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
        {
            AddIssue(
                issues,
                ModLoadOrderIssueKind.CannotDetermine,
                families.Select(item => item.Mod.Id),
                modsById,
                "W aktywnych modach wykryto jednocześnie BepInEx i MelonLoader; brak wspólnej, udokumentowanej kolejności między tymi loaderami.",
                "Priorytety porównano wyłącznie w obrębie MelonLoader; kolejności między loaderami nie ustalono.");
        }

        var values = new Dictionary<Guid, int>();
        foreach (var (mod, family) in families)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (family != "MelonLoader")
                continue;

            var parsedValues = new List<int>();
            var hasInvalidPriority = false;
            foreach (var declaration in declarationsBySource[mod.Id].Where(edge => edge.Kind == ModDependencyKind.LoadPriority))
            {
                if (declaration.Confidence == ModIdentityConfidence.Unknown
                    || declaration.IsTargetAmbiguous)
                {
                    AddIssue(
                        issues,
                        ModLoadOrderIssueKind.CannotDetermine,
                        [mod.Id],
                        modsById,
                        $"{mod.Name}: deklaracja MelonPriority ma niepotwierdzone lub niejednoznaczne źródło.",
                        "Nie użyto tej deklaracji priorytetu.");
                    hasInvalidPriority = true;
                    continue;
                }

                if (!int.TryParse(
                    declaration.TargetValue,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var priority))
                {
                    AddIssue(
                        issues,
                        ModLoadOrderIssueKind.CannotDetermine,
                        [mod.Id],
                        modsById,
                        $"{mod.Name}: deklaracja MelonPriority „{declaration.RawDeclaration}” nie zawiera prawidłowego priorytetu całkowitego.",
                        "Nie użyto tej deklaracji priorytetu.");
                    hasInvalidPriority = true;
                    continue;
                }
                parsedValues.Add(priority);
            }

            if (hasInvalidPriority)
                continue;

            var distinctValues = parsedValues.Distinct().ToArray();
            if (distinctValues.Length > 1)
            {
                AddIssue(
                    issues,
                    ModLoadOrderIssueKind.ConflictingRequirements,
                    [mod.Id],
                    modsById,
                    $"{mod.Name}: zawiera sprzeczne wartości MelonPriority ({string.Join(", ", distinctValues.Order())}).",
                    "Nie zastosowano arbitralnego priorytetu.");
                continue;
            }
            values[mod.Id] = distinctValues.Length == 0 ? 0 : distinctValues[0];
        }

        var priorityGroups = values.GroupBy(item => item.Value).OrderBy(group => group.Key).ToArray();
        for (var left = 0; left < priorityGroups.Length; left++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var right = left + 1; right < priorityGroups.Length; right++)
            {
                foreach (var (before, beforePriority) in priorityGroups[left])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var (after, afterPriority) in priorityGroups[right])
                    {
                        var raw = $"{modsById[before].Name} ({beforePriority}) before {modsById[after].Name} ({afterPriority})";
                        constraints.Add(new LoadConstraint(
                            before, after, before, ModLoadOrderConstraintKind.LoaderPriority,
                            "MelonLoader MelonPriority", raw, ModIdentityConfidence.Confirmed));
                    }
                }
            }
        }
    }

    private static string? ResolveLoaderFamily(
        Mod mod,
        IEnumerable<ModDependencyGraphEdge> edges)
    {
        if (mod.Identity?.RequiredModLoader is { } loader
            && (loader.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
                || loader.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase)))
        {
            return loader.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
                ? "BepInEx"
                : "MelonLoader";
        }

        var sourceNames = edges.Select(edge => edge.Source).ToArray();
        if (sourceNames.Any(source => source.Contains("BepInDependency", StringComparison.OrdinalIgnoreCase)))
            return "BepInEx";
        if (sourceNames.Any(source => source.Contains("Melon", StringComparison.OrdinalIgnoreCase)))
            return "MelonLoader";
        return null;
    }

    private static bool RequiresOrderingForSingleMod(ModDependencyGraphEdge edge, Guid modId) =>
        edge.SourceModId == modId && IsOrderingEdge(edge)
        && (edge.Kind is ModDependencyKind.Required or ModDependencyKind.LoadAfter
            || edge.TargetRelayModId == modId)
        && !(edge.IsBundledInPackage && edge.TargetRelayModId == modId);

    private static bool IsOrderingEdge(ModDependencyGraphEdge edge) =>
        edge.Kind is (ModDependencyKind.Required
            or ModDependencyKind.Optional
            or ModDependencyKind.LoadBefore
            or ModDependencyKind.LoadAfter)
        && edge.TargetKind is not (ModDependencyTargetKind.Loader or ModDependencyTargetKind.Game
            or ModDependencyTargetKind.Process or ModDependencyTargetKind.Runtime or ModDependencyTargetKind.Platform);

    private static string DescribeAnalysis(ModDependencyAnalysisStatus status) => status switch
    {
        ModDependencyAnalysisStatus.Failed or ModDependencyAnalysisStatus.AnalysisFailed
            => "Analiza zależności nie powiodła się.",
        ModDependencyAnalysisStatus.Partial => "Analiza zależności jest niepełna.",
        ModDependencyAnalysisStatus.Ambiguous => "Deklaracje zależności są niejednoznaczne.",
        ModDependencyAnalysisStatus.ManifestNotFound => "Nie znaleziono manifestu zależności.",
        ModDependencyAnalysisStatus.Analyzing => "Analiza zależności jest w toku.",
        ModDependencyAnalysisStatus.NoDependencies => "Nie wykryto deklarowanych zależności.",
        _ => "Brak metadanych pozwalających ocenić zależności."
    };

    private static bool IsEngineDeclaration(
        string engine,
        ModDependencyGraphEdge edge,
        IReadOnlyDictionary<Guid, Mod> modsById)
    {
        if (edge.Kind == ModDependencyKind.LoadPriority)
            return engine == "UN";
        if (!modsById.TryGetValue(edge.SourceModId, out var source))
            return false;
        return engine switch
        {
            "GE" => source.Identity?.Engine.Equals("GE", StringComparison.OrdinalIgnoreCase) == true,
            "UN" => source.Identity?.Engine.Equals("UN", StringComparison.OrdinalIgnoreCase) == true,
            _ => false
        };
    }

    private static IReadOnlyList<SortNode> TopologicalOrder(
        IReadOnlyList<Mod> activeMods,
        IReadOnlyList<LoadConstraint> constraints,
        CancellationToken cancellationToken)
    {
        var nodes = activeMods.ToDictionary(mod => mod.Id, mod => new SortNode(mod.Id, mod.Name));
        var outgoing = nodes.Keys.ToDictionary(id => id, _ => new HashSet<Guid>());
        var incomingCount = nodes.Keys.ToDictionary(id => id, _ => 0);
        foreach (var constraint in constraints)
        {
            if (constraint.BeforeModId == constraint.AfterModId
                || !nodes.ContainsKey(constraint.BeforeModId)
                || !nodes.ContainsKey(constraint.AfterModId)
                || !outgoing[constraint.BeforeModId].Add(constraint.AfterModId))
            {
                continue;
            }
            incomingCount[constraint.AfterModId]++;
        }

        var comparer = Comparer<Guid>.Create((left, right) =>
        {
            if (left == right)
                return 0;
            var comparison = StringComparer.OrdinalIgnoreCase.Compare(nodes[left].Name, nodes[right].Name);
            return comparison != 0 ? comparison : left.CompareTo(right);
        });
        var ready = new SortedSet<Guid>(comparer);
        foreach (var (modId, count) in incomingCount)
        {
            if (count == 0)
                ready.Add(modId);
        }

        var result = new List<SortNode>(nodes.Count);
        while (ready.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = ready.Min;
            ready.Remove(next);
            result.Add(nodes[next]);
            foreach (var target in outgoing[next].Order())
            {
                incomingCount[target]--;
                if (incomingCount[target] == 0)
                    ready.Add(target);
            }
        }
        return result;
    }

    private static IReadOnlyList<Guid[]> FindCycles(
        IReadOnlySet<Guid> nodeIds,
        IReadOnlyList<LoadConstraint> constraints,
        CancellationToken cancellationToken)
    {
        var adjacency = nodeIds.ToDictionary(id => id, _ => new HashSet<Guid>());
        var reverse = nodeIds.ToDictionary(id => id, _ => new HashSet<Guid>());
        foreach (var constraint in constraints)
        {
            if (!nodeIds.Contains(constraint.BeforeModId)
                || !nodeIds.Contains(constraint.AfterModId))
            {
                continue;
            }
            adjacency[constraint.BeforeModId].Add(constraint.AfterModId);
            reverse[constraint.AfterModId].Add(constraint.BeforeModId);
        }

        var visited = new HashSet<Guid>();
        var finishOrder = new List<Guid>(nodeIds.Count);
        foreach (var start in nodeIds.Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(start))
                continue;
            var stack = new Stack<(Guid Node, Guid[] Targets, int Index)>();
            stack.Push((start, adjacency[start].Order().ToArray(), 0));
            while (stack.TryPop(out var frame))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (frame.Index == frame.Targets.Length)
                {
                    finishOrder.Add(frame.Node);
                    continue;
                }
                var target = frame.Targets[frame.Index];
                stack.Push((frame.Node, frame.Targets, frame.Index + 1));
                if (visited.Add(target))
                    stack.Push((target, adjacency[target].Order().ToArray(), 0));
            }
        }

        visited.Clear();
        var cycles = new List<Guid[]>();
        for (var index = finishOrder.Count - 1; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = finishOrder[index];
            if (!visited.Add(start))
                continue;
            var component = new List<Guid>();
            var pending = new Stack<Guid>();
            pending.Push(start);
            while (pending.TryPop(out var current))
            {
                component.Add(current);
                foreach (var source in reverse[current].Order())
                {
                    if (visited.Add(source))
                        pending.Push(source);
                }
            }

            if (component.Count > 1 || adjacency[component[0]].Contains(component[0]))
                cycles.Add(component.Order().ToArray());
        }
        return cycles;
    }

    private static void AddIssue(
        ICollection<ModLoadOrderIssue> issues,
        ModLoadOrderIssueKind kind,
        IEnumerable<Guid> modIds,
        IReadOnlyDictionary<Guid, Mod> modsById,
        string reason,
        string action)
    {
        var ids = modIds
            .Where(id => id != Guid.Empty && modsById.ContainsKey(id))
            .Distinct()
            .Order()
            .ToArray();
        var stableKey = $"{kind}|{string.Join(",", ids.Select(id => id.ToString("D")))}|{reason}";
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableKey))).ToLowerInvariant();
        if (issues.Any(issue => issue.Id == id))
            return;
        issues.Add(new ModLoadOrderIssue
        {
            Id = id,
            Kind = kind,
            ModIds = ids,
            ModNames = ids.Select(modId => modsById[modId].Name).ToArray(),
            Reason = reason,
            Action = action
        });
    }

    private static ModLoadOrderRecord CreateRecord(
        Guid gameId,
        string engine,
        ModLoadOrderStatus status,
        IReadOnlyList<Guid> predicted,
        IReadOnlyList<Guid> unordered,
        IReadOnlyList<LoadConstraint> constraints,
        IReadOnlyList<ModLoadOrderIssue> issues,
        string snapshot) =>
        new()
        {
            GameId = gameId,
            Engine = engine,
            Status = status,
            PredictedModIds = predicted,
            UnorderedModIds = unordered,
            Constraints = constraints.Select(item => new ModLoadOrderConstraint
            {
                BeforeModId = item.BeforeModId,
                AfterModId = item.AfterModId,
                DeclaringModId = item.DeclaringModId,
                Kind = item.Kind,
                Source = item.Source,
                RawDeclaration = item.RawDeclaration,
                Confidence = item.Confidence
            }).ToArray(),
            Issues = issues.ToArray(),
            Snapshot = snapshot,
            EvaluationVersion = ModLoadOrderRecord.CurrentEvaluationVersion,
            EvaluatedAt = DateTimeOffset.UtcNow,
            ActualModIds = null,
            WasAppliedToLoader = false
        };

    private static string ResolveEngine(string engineName)
    {
        if (engineName.Equals("GE", StringComparison.OrdinalIgnoreCase)
            || engineName.Contains("Godot", StringComparison.OrdinalIgnoreCase))
        {
            return "GE";
        }
        if (engineName.Equals("UE", StringComparison.OrdinalIgnoreCase)
            || engineName.Contains("Unreal", StringComparison.OrdinalIgnoreCase))
        {
            return "UE";
        }
        if (engineName.Equals("UN", StringComparison.OrdinalIgnoreCase)
            || engineName.Contains("Unity", StringComparison.OrdinalIgnoreCase))
        {
            return "UN";
        }
        return "Unknown";
    }

    private static string FormatNames(IEnumerable<Guid> modIds, IReadOnlyDictionary<Guid, Mod> modsById) =>
        string.Join(", ", modIds.Where(modsById.ContainsKey).Select(id => modsById[id].Name));

    private static string GetName(IReadOnlyDictionary<Guid, Mod> modsById, Guid modId) =>
        modsById.TryGetValue(modId, out var mod) ? mod.Name : "nierozpoznany mod";

    private static bool IsActive(Mod mod) =>
        mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase);

    private async Task<string> CaptureSnapshotAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite
        }.ToString();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var snapshot = await ModDependencyCheckService.CaptureSnapshotAsync(
            connection,
            transaction,
            game,
            mods,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return snapshot;
    }
}
