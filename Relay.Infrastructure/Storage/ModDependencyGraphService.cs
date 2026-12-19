using System.Text;
using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class ModDependencyGraphService(IModDependencyGraphRepository repository) : IModDependencyGraphService
{
    private sealed record InstalledIdentity(
        Guid RelayModId,
        string Identifier,
        string? Name,
        string? Version,
        bool IsInstalled);

    public async Task<ModDependencyGraph> GetGraphAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        if (gameId == Guid.Empty)
            throw new ArgumentException("Id gry nie może być pusty.", nameof(gameId));
        var snapshot = await repository.GetDependencyGraphSnapshotAsync(gameId, cancellationToken);
        return BuildGraph(snapshot, cancellationToken);
    }

    public async Task<ModDependencyGraph> GetGraphForPlannedModsAsync(
        Guid gameId,
        IReadOnlyList<Mod> plannedMods,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plannedMods);
        if (gameId == Guid.Empty)
            throw new ArgumentException("Id gry nie może być pusty.", nameof(gameId));

        var snapshot = await repository.GetDependencyGraphSnapshotAsync(gameId, cancellationToken);
        if (!PlannedModSetValidator.MatchesPersistedSnapshot(gameId, snapshot.Mods, plannedMods))
            throw new InvalidOperationException("Dane modów zmieniły się przed zbudowaniem planowanego grafu.");

        var plannedById = plannedMods.ToDictionary(mod => mod.Id);
        var currentById = snapshot.Mods.ToDictionary(mod => mod.Id);
        var changedIdentityIds = plannedMods
            .Where(mod => !string.Equals(
                JsonSerializer.Serialize(mod.Identity),
                JsonSerializer.Serialize(currentById[mod.Id].Identity),
                StringComparison.Ordinal))
            .Select(mod => mod.Id)
            .ToHashSet();
        if (changedIdentityIds.Count == 0)
            return BuildGraph(snapshot with { Mods = plannedMods }, cancellationToken);

        var sources = snapshot.Sources
            .Where(source => !changedIdentityIds.Contains(source.SourceModId))
            .ToList();
        var declarations = snapshot.Declarations
            .Where(declaration => !changedIdentityIds.Contains(declaration.SourceModId))
            .ToList();
        foreach (var modId in changedIdentityIds)
        {
            var mod = plannedById[modId];
            if (mod.Identity is not { } identity)
                continue;

            var analysis = identity.DependencyAnalysis;
            sources.Add(new ModDependencyGraphSource
            {
                GameId = gameId,
                SourceModId = mod.Id,
                ContentSha256 = identity.ContentSha256,
                Status = analysis.Status,
                AnalyzedAt = analysis.AnalyzedAt,
                Diagnostics = analysis.Diagnostics
            });
            declarations.AddRange(analysis.Declarations.Select(declaration =>
                new ModDependencyGraphDeclaration
                {
                    GameId = gameId,
                    SourceModId = mod.Id,
                    Declaration = declaration
                }));
        }

        return BuildGraph(snapshot with
        {
            Mods = plannedMods,
            Sources = sources,
            Declarations = declarations
        }, cancellationToken);
    }

    public async Task<ModDependencyGraphTraversal> GetDependenciesAsync(
        Guid gameId,
        Guid modId,
        bool includeIndirect = true,
        bool includeOptional = true,
        CancellationToken cancellationToken = default)
    {
        var graph = await GetGraphAsync(gameId, cancellationToken);
        EnsureGameModExists(graph, modId);

        var edgesBySource = GetTraversableEdges(graph, includeOptional)
            .GroupBy(edge => edge.SourceModId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var visited = new HashSet<Guid> { modId };
        var pending = new Queue<(Guid ModId, int Depth)>();
        pending.Enqueue((modId, 0));
        var depths = new Dictionary<string, int>(StringComparer.Ordinal);
        var selectedEdges = new List<ModDependencyGraphEdge>();
        var nodesByKey = graph.Nodes.ToDictionary(node => node.Key, StringComparer.Ordinal);

        while (pending.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!edgesBySource.TryGetValue(current.ModId, out var outgoing))
                continue;

            selectedEdges.AddRange(outgoing);
            foreach (var edge in outgoing)
            {
                if (!depths.TryGetValue(edge.TargetNodeKey, out var previousDepth)
                    || current.Depth + 1 < previousDepth)
                {
                    depths[edge.TargetNodeKey] = current.Depth + 1;
                }

                if (includeIndirect
                    && edge.TargetRelayModId is Guid targetModId
                    && !edge.IsBundledInPackage
                    && visited.Add(targetModId))
                {
                    pending.Enqueue((targetModId, current.Depth + 1));
                }
            }

            if (!includeIndirect)
                break;
        }

        return new ModDependencyGraphTraversal
        {
            Nodes = depths
                .Where(pair => nodesByKey.ContainsKey(pair.Key))
                .Select(pair => new ModDependencyGraphReachableNode
                {
                    Node = nodesByKey[pair.Key],
                    Depth = pair.Value
                })
                .OrderBy(item => item.Depth)
                .ThenBy(item => item.Node.TargetKind)
                .ThenBy(item => item.Node.TargetIdentifier, StringComparer.Ordinal)
                .ToArray(),
            Edges = selectedEdges
                .Distinct()
                .OrderBy(edge => edge.SourceModId)
                .ThenBy(edge => edge.Kind)
                .ThenBy(edge => edge.TargetNodeKey, StringComparer.Ordinal)
                .ToArray()
        };
    }

    public async Task<ModDependencyGraphTraversal> GetDependentsAsync(
        Guid gameId,
        Guid modId,
        bool includeIndirect = true,
        bool includeOptional = true,
        CancellationToken cancellationToken = default)
    {
        var graph = await GetGraphAsync(gameId, cancellationToken);
        EnsureGameModExists(graph, modId);

        var edgesByTarget = GetTraversableEdges(graph, includeOptional)
            .Where(edge => edge.TargetRelayModId.HasValue && !edge.IsBundledInPackage)
            .GroupBy(edge => edge.TargetRelayModId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var nodesByKey = graph.Nodes.ToDictionary(node => node.Key, StringComparer.Ordinal);
        var visited = new HashSet<Guid> { modId };
        var pending = new Queue<(Guid ModId, int Depth)>();
        pending.Enqueue((modId, 0));
        var depths = new Dictionary<Guid, int>();
        var selectedEdges = new List<ModDependencyGraphEdge>();

        while (pending.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!edgesByTarget.TryGetValue(current.ModId, out var incoming))
                continue;

            foreach (var edge in incoming)
            {
                selectedEdges.Add(edge);
                var depth = current.Depth + 1;
                if (!depths.TryGetValue(edge.SourceModId, out var previousDepth)
                    || depth < previousDepth)
                {
                    depths[edge.SourceModId] = depth;
                }

                if (includeIndirect && visited.Add(edge.SourceModId))
                    pending.Enqueue((edge.SourceModId, depth));
            }

            if (!includeIndirect)
                break;
        }

        return new ModDependencyGraphTraversal
        {
            Nodes = depths
                .Select(pair => nodesByKey[CreateRelayNodeKey(pair.Key)])
                .Select(node => new ModDependencyGraphReachableNode
                {
                    Node = node,
                    Depth = depths[node.RelayModId!.Value]
                })
                .OrderBy(item => item.Depth)
                .ThenBy(item => item.Node.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            Edges = selectedEdges
                .Distinct()
                .OrderBy(edge => edge.SourceModId)
                .ThenBy(edge => edge.Kind)
                .ThenBy(edge => edge.TargetNodeKey, StringComparer.Ordinal)
                .ToArray()
        };
    }

    public async Task<ModDependencyGraphTraversal> GetDependentsAsync(
        Guid gameId,
        ModDependencyTargetKind targetKind,
        string targetIdentifier,
        bool includeIndirect = true,
        bool includeOptional = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetIdentifier);
        var graph = await GetGraphAsync(gameId, cancellationToken);
        var dependencyEdges = GetTraversableEdges(graph, includeOptional);
        var directEdges = dependencyEdges
                .Where(edge => edge.TargetKind == targetKind
                    && string.Equals(
                        edge.TargetIdentifier,
                        targetIdentifier.Trim(),
                        StringComparison.OrdinalIgnoreCase))
                .ToArray();
        if (directEdges.Length == 0)
                return new ModDependencyGraphTraversal();

        var edgesByTarget = dependencyEdges
                .Where(edge => edge.TargetRelayModId.HasValue && !edge.IsBundledInPackage)
                .GroupBy(edge => edge.TargetRelayModId!.Value)
                .ToDictionary(group => group.Key, group => group.ToArray());
        var nodesByKey = graph.Nodes.ToDictionary(node => node.Key, StringComparer.Ordinal);
        var visited = new HashSet<Guid>();
        var pending = new Queue<(Guid ModId, int Depth)>();
        var depths = new Dictionary<Guid, int>();
        var selectedEdges = new List<ModDependencyGraphEdge>(directEdges);

        foreach (var edge in directEdges)
        {
                if (!depths.TryGetValue(edge.SourceModId, out var previousDepth) || previousDepth > 1)
                    depths[edge.SourceModId] = 1;
                if (includeIndirect && visited.Add(edge.SourceModId))
                    pending.Enqueue((edge.SourceModId, 1));
        }

        while (pending.TryDequeue(out var current))
        {
                cancellationToken.ThrowIfCancellationRequested();
                if (!edgesByTarget.TryGetValue(current.ModId, out var incoming))
                    continue;

                foreach (var edge in incoming)
                {
                    selectedEdges.Add(edge);
                    var depth = current.Depth + 1;
                    if (!depths.TryGetValue(edge.SourceModId, out var previousDepth)
                        || depth < previousDepth)
                    {
                        depths[edge.SourceModId] = depth;
                    }

                    if (includeIndirect && visited.Add(edge.SourceModId))
                        pending.Enqueue((edge.SourceModId, depth));
                }
        }

        return new ModDependencyGraphTraversal
        {
                Nodes = depths
                    .Select(pair => new ModDependencyGraphReachableNode
                    {
                        Node = nodesByKey[CreateRelayNodeKey(pair.Key)],
                        Depth = pair.Value
                    })
                    .OrderBy(item => item.Depth)
                    .ThenBy(item => item.Node.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                Edges = selectedEdges
                    .Distinct()
                    .OrderBy(edge => edge.SourceModId)
                    .ThenBy(edge => edge.Kind)
                    .ThenBy(edge => edge.TargetNodeKey, StringComparer.Ordinal)
                    .ToArray()
        };
    }

    internal static ModDependencyGraph BuildGraph(
        ModDependencyGraphSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var gameId = snapshot.GameId;
        var mods = snapshot.Mods;
        var nodes = new Dictionary<string, ModDependencyGraphNode>(StringComparer.Ordinal);
        var edges = new List<ModDependencyGraphEdge>();
        var sources = snapshot.Sources.ToDictionary(source => source.SourceModId);
        var declarationsByMod = snapshot.Declarations
            .GroupBy(item => item.SourceModId)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Declaration).ToArray());
        var aliases = BuildAliases(mods);
        foreach (var source in snapshot.ConnectSources.Where(source =>
                     source.Platform == ConnectPlatform.Thunderstore
                     && source.Status == ConnectSourceStatus.Confirmed
                     && source.RecognitionMethod == ConnectRecognitionMethod.PlatformApi
                     && source.LastVerifiedAt is not null))
        {
            var mod = mods.FirstOrDefault(mod => mod.Id == source.ModId);
            if (mod?.Identity is { } identity && source.Evidence.Any(evidence =>
                evidence.Kind == "ThunderstoreArchiveManifest"
                && evidence.Confidence == ModIdentityConfidence.Confirmed
                && evidence.Value == $"{source.PackageId}-{identity.Version}"))
                AddAlias(aliases, ModDependencyTargetKind.Package, source.PackageId, mod, identity.Name, identity.Version);
        }

        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = mod.Identity;
            var nodeKey = CreateRelayNodeKey(mod.Id);
            nodes[nodeKey] = new ModDependencyGraphNode
            {
                Key = nodeKey,
                GameId = gameId,
                TargetKind = ModDependencyTargetKind.Mod,
                TargetIdentifier = identity?.OriginalId ?? mod.Id.ToString("D"),
                RelayModId = mod.Id,
                Name = identity?.Name ?? mod.Name,
                Version = identity?.Version ?? mod.Version,
                IsInLibrary = true,
                IsInstalled = IsActive(mod)
            };

            if (TryGetManagedLoaderName(mod, out var loaderName))
            {
                AddInstalledIdentityNode(
                    nodes,
                    gameId,
                    ModDependencyTargetKind.Loader,
                    loaderName,
                    mod.Id,
                    mod.Name,
                    mod.Version,
                    isConfirmed: true,
                    isInstalled: IsActive(mod));
            }

            if (identity is null)
                continue;

            AddInstalledIdentityNode(
                nodes,
                gameId,
                ModDependencyTargetKind.Package,
                identity.OriginalId,
                mod.Id,
                identity.Name ?? mod.Name,
                identity.Version ?? mod.Version,
                identity.Confidence == ModIdentityConfidence.Confirmed,
                IsActive(mod));
            if (identity.Engine.Equals("GE", StringComparison.OrdinalIgnoreCase)
                && identity.Confidence == ModIdentityConfidence.Confirmed)
            {
                AddInstalledIdentityNode(
                    nodes,
                    gameId,
                    ModDependencyTargetKind.Mod,
                    identity.OriginalId,
                    mod.Id,
                    identity.Name ?? mod.Name,
                    identity.Version ?? mod.Version,
                    isConfirmed: true,
                    isInstalled: IsActive(mod));
            }

            foreach (var plugin in identity.Plugins)
            {
                AddInstalledIdentityNode(
                    nodes,
                    gameId,
                    ModDependencyTargetKind.Mod,
                    plugin.OriginalId,
                    mod.Id,
                    plugin.Name ?? identity.Name ?? mod.Name,
                    plugin.Version ?? identity.Version ?? mod.Version,
                    plugin.Confidence == ModIdentityConfidence.Confirmed,
                    IsActive(mod));
                AddInstalledIdentityNode(
                    nodes,
                    gameId,
                    ModDependencyTargetKind.Assembly,
                    plugin.AssemblyName,
                    mod.Id,
                    plugin.Name ?? identity.Name ?? mod.Name,
                    plugin.Version ?? identity.Version ?? mod.Version,
                    isConfirmed: true,
                    isInstalled: IsActive(mod));
            }

            if (!sources.TryGetValue(mod.Id, out var source))
                continue;
            if (!declarationsByMod.TryGetValue(mod.Id, out var declarations))
                declarations = [];

            for (var index = 0; index < declarations.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var declaration = declarations[index];
                var targetIdentifier = GetTargetIdentifier(declaration);
                var isReliable = declaration.Confidence != ModIdentityConfidence.Unknown;
                var targetCandidates = targetIdentifier is not null && isReliable
                    ? FindAliases(aliases, declaration.TargetKind, targetIdentifier)
                    : [];
                var distinctTargetMods = targetCandidates
                    .Select(candidate => candidate.RelayModId)
                    .Distinct()
                    .ToArray();
                var isAmbiguous = distinctTargetMods.Length > 1;
                Guid? targetRelayModId = distinctTargetMods.Length == 1
                    ? distinctTargetMods[0]
                    : declaration.IsBundledInPackage
                        ? mod.Id
                        : null;
                var installedIdentity = distinctTargetMods.Length == 1
                    ? targetCandidates.First(candidate => candidate.RelayModId == distinctTargetMods[0])
                    : null;
                var targetNodeKey = targetIdentifier is null || !isReliable
                    ? CreateUnknownNodeKey(mod.Id, index)
                    : installedIdentity is not null
                        ? CreateInstalledNodeKey(
                            declaration.TargetKind,
                            installedIdentity.Identifier,
                            installedIdentity.RelayModId)
                        : declaration.IsBundledInPackage
                            ? CreateInstalledNodeKey(declaration.TargetKind, targetIdentifier, mod.Id)
                            : CreateTargetNodeKey(declaration.TargetKind, targetIdentifier);
                var targetNode = new ModDependencyGraphNode
                {
                    Key = targetNodeKey,
                    GameId = gameId,
                    TargetKind = declaration.TargetKind,
                    TargetIdentifier = targetIdentifier ?? declaration.RawDeclaration,
                    RelayModId = targetRelayModId,
                    Name = installedIdentity?.Name ?? declaration.TargetName,
                    Version = installedIdentity?.Version ?? declaration.TargetVersion,
                    IsInLibrary = targetRelayModId.HasValue,
                    IsInstalled = installedIdentity?.IsInstalled
                        ?? (declaration.IsBundledInPackage && IsActive(mod)),
                    IsAmbiguous = isAmbiguous,
                    IsUnresolved = !targetRelayModId.HasValue
                };
                AddNode(nodes, targetNode);

                edges.Add(new ModDependencyGraphEdge
                {
                    GameId = gameId,
                    SourceModId = mod.Id,
                    DeclaringModId = declaration.DeclaringModId,
                    DeclaringPackageId = declaration.DeclaringPackageId,
                    TargetNodeKey = targetNodeKey,
                    TargetIdentifier = targetIdentifier,
                    TargetKind = declaration.TargetKind,
                    TargetRelayModId = targetRelayModId,
                    IsTargetAmbiguous = isAmbiguous,
                    Kind = declaration.Kind,
                    RawDeclaration = declaration.RawDeclaration,
                    TargetVersion = declaration.TargetVersion,
                    VersionRequirement = declaration.VersionRequirement,
                    VersionConstraintKind = declaration.VersionConstraintKind,
                    TargetValue = declaration.TargetValue,
                    Source = declaration.Source,
                    Confidence = declaration.Confidence,
                    SourceContentSha256 = source.ContentSha256,
                    AnalyzedAt = source.AnalyzedAt,
                    AnalysisStatus = source.Status,
                    IsBundledInPackage = declaration.IsBundledInPackage,
                    TargetMustLoadBefore = declaration.TargetMustLoadBefore,
                    IsDuplicate = declaration.IsDuplicate,
                    IsSelfReference = declaration.IsSelfReference
                });
            }
        }

        var cycles = FindCycles(mods, edges, cancellationToken);
        return new ModDependencyGraph
        {
            GameId = gameId,
            Sources = snapshot.Sources,
            Nodes = nodes.Values
                .OrderBy(node => node.TargetKind)
                .ThenBy(node => node.TargetIdentifier, StringComparer.Ordinal)
                .ThenBy(node => node.RelayModId)
                .ToArray(),
            Edges = edges
                .OrderBy(edge => edge.SourceModId)
                .ThenBy(edge => edge.Kind)
                .ThenBy(edge => edge.TargetNodeKey, StringComparer.Ordinal)
                .ThenBy(edge => edge.Source, StringComparer.Ordinal)
                .ToArray(),
            Cycles = cycles
        };
    }

    private static Dictionary<string, List<InstalledIdentity>> BuildAliases(
        IReadOnlyList<Mod> mods)
    {
        var aliases = new Dictionary<string, List<InstalledIdentity>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods)
        {
            if (TryGetManagedLoaderName(mod, out var loaderName))
                AddAlias(aliases, ModDependencyTargetKind.Loader, loaderName, mod, mod.Name, mod.Version);

            var identity = mod.Identity;
            if (identity is null)
                continue;

            if (identity.Confidence == ModIdentityConfidence.Confirmed)
                AddAlias(aliases, ModDependencyTargetKind.Package, identity.OriginalId, mod, identity.Name, identity.Version);
            if (identity.Engine.Equals("GE", StringComparison.OrdinalIgnoreCase)
                && identity.Confidence == ModIdentityConfidence.Confirmed)
                AddAlias(aliases, ModDependencyTargetKind.Mod, identity.OriginalId, mod, identity.Name, identity.Version);

            foreach (var plugin in identity.Plugins)
            {
                if (plugin.Confidence == ModIdentityConfidence.Confirmed)
                    AddAlias(aliases, ModDependencyTargetKind.Mod, plugin.OriginalId, mod, plugin.Name, plugin.Version);

                AddAlias(aliases, ModDependencyTargetKind.Assembly, plugin.AssemblyName, mod, plugin.Name, plugin.Version);
                AddAlias(aliases, ModDependencyTargetKind.Library, plugin.AssemblyName, mod, plugin.Name, plugin.Version);
            }
        }

        return aliases;
    }

    private static void AddAlias(
        IDictionary<string, List<InstalledIdentity>> aliases,
        ModDependencyTargetKind kind,
        string? identifier,
        Mod mod,
        string? name,
        string? version)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return;

        var key = CreateAliasKey(kind, identifier);
        if (!aliases.TryGetValue(key, out var candidates))
        {
            candidates = [];
            aliases.Add(key, candidates);
        }

        candidates.Add(new InstalledIdentity(
            mod.Id,
            identifier.Trim(),
            name ?? mod.Name,
            version ?? mod.Version,
            IsActive(mod)));
    }

    private static void AddInstalledIdentityNode(
        IDictionary<string, ModDependencyGraphNode> nodes,
        Guid gameId,
        ModDependencyTargetKind kind,
        string? identifier,
        Guid relayModId,
        string? name,
        string? version,
        bool isConfirmed,
        bool isInstalled)
    {
        if (!isConfirmed || string.IsNullOrWhiteSpace(identifier))
            return;

        var target = identifier.Trim();
        AddNode(nodes, new ModDependencyGraphNode
        {
            Key = CreateInstalledNodeKey(kind, target, relayModId),
            GameId = gameId,
            TargetKind = kind,
            TargetIdentifier = target,
            RelayModId = relayModId,
            Name = name,
            Version = version,
            IsInLibrary = true,
            IsInstalled = isInstalled
        });
    }

    private static IReadOnlyList<InstalledIdentity> FindAliases(
        IReadOnlyDictionary<string, List<InstalledIdentity>> aliases,
        ModDependencyTargetKind kind,
        string identifier) =>
        aliases.TryGetValue(CreateAliasKey(kind, identifier), out var candidates)
            ? candidates
            : [];

    private static string? GetTargetIdentifier(ModDependencyDeclaration declaration)
    {
        switch (declaration.TargetKind)
        {
            case ModDependencyTargetKind.Mod:
                return First(declaration.TargetModId, QualifiedName(declaration), declaration.TargetName);
            case ModDependencyTargetKind.Package:
                return First(declaration.TargetPackageId, QualifiedName(declaration), declaration.TargetName);
            case ModDependencyTargetKind.Assembly:
            case ModDependencyTargetKind.Library:
                return First(declaration.TargetName, declaration.TargetValue);
            case ModDependencyTargetKind.Loader:
                return First(declaration.TargetName, declaration.TargetValue);
            default:
                return First(declaration.TargetValue, declaration.TargetName);
        }
    }

    private static string? QualifiedName(ModDependencyDeclaration declaration) =>
        !string.IsNullOrWhiteSpace(declaration.TargetNamespace)
        && !string.IsNullOrWhiteSpace(declaration.TargetName)
            ? $"{declaration.TargetNamespace.Trim()}-{declaration.TargetName.Trim()}"
            : null;

    private static string? First(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string CreateAliasKey(ModDependencyTargetKind kind, string identifier) =>
        $"{(int)kind}\u001f{identifier.Trim()}";

    private static string CreateTargetNodeKey(
        ModDependencyTargetKind kind,
        string identifier) =>
        $"target:{(int)kind}:{Convert.ToHexString(Encoding.UTF8.GetBytes(identifier.Trim()))}";

    private static string CreateInstalledNodeKey(
        ModDependencyTargetKind kind,
        string identifier,
        Guid relayModId) =>
        $"{CreateTargetNodeKey(kind, identifier)}:owner:{relayModId:D}";

    private static string CreateUnknownNodeKey(Guid sourceModId, int declarationIndex) =>
        $"unknown:{sourceModId:D}:{declarationIndex}";

    private static string CreateRelayNodeKey(Guid modId) => $"relay-mod:{modId:D}";

    private static bool TryGetManagedLoaderName(Mod mod, out string loaderName)
    {
        const string prefix = "Relay Managed Loader: ";
        if (mod.ModType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            loaderName = mod.ModType[prefix.Length..].Trim();
            return !string.IsNullOrWhiteSpace(loaderName);
        }

        loaderName = string.Empty;
        return false;
    }

    private static bool IsActive(Mod mod) =>
        mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase);

    private static void AddNode(
        IDictionary<string, ModDependencyGraphNode> nodes,
        ModDependencyGraphNode node)
    {
        if (!nodes.TryGetValue(node.Key, out var existing))
        {
            nodes.Add(node.Key, node);
            return;
        }

        if (existing.RelayModId == node.RelayModId
            && existing.IsInstalled == node.IsInstalled
            && existing.IsAmbiguous == node.IsAmbiguous)
        {
            return;
        }

        nodes[node.Key] = existing with
        {
            RelayModId = null,
            Name = null,
            Version = null,
            IsInstalled = false,
            IsAmbiguous = existing.IsAmbiguous || node.IsAmbiguous || existing.RelayModId != node.RelayModId,
            IsUnresolved = true
        };
    }

    private static IReadOnlyList<ModDependencyGraphEdge> GetTraversableEdges(
        ModDependencyGraph graph,
        bool includeOptional) =>
        graph.Edges
            .Where(edge => IsDependencyKind(edge.Kind, includeOptional))
            .ToArray();

    private static void EnsureGameModExists(ModDependencyGraph graph, Guid modId)
    {
        if (modId == Guid.Empty)
            throw new ArgumentException("Id moda nie może być pusty.", nameof(modId));
        if (!graph.Nodes.Any(node => node.RelayModId == modId && node.Key == CreateRelayNodeKey(modId)))
            throw new KeyNotFoundException($"Mod {modId:D} nie istnieje w grafie gry {graph.GameId:D}.");
    }

    private static IReadOnlyList<ModDependencyGraphCycle> FindCycles(
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyGraphEdge> edges,
        CancellationToken cancellationToken)
    {
        var adjacency = mods.ToDictionary(mod => mod.Id, _ => new HashSet<Guid>());
        foreach (var edge in edges.Where(edge => IsDependencyKind(edge.Kind, includeOptional: true)
            && edge.TargetRelayModId.HasValue
            && !edge.IsBundledInPackage))
        {
            adjacency[edge.SourceModId].Add(edge.TargetRelayModId!.Value);
        }

        var reverse = adjacency.Keys.ToDictionary(id => id, _ => new HashSet<Guid>());
        foreach (var (source, targets) in adjacency)
        {
            foreach (var target in targets)
                reverse[target].Add(source);
        }

        var visited = new HashSet<Guid>();
        var order = new List<Guid>(adjacency.Count);
        foreach (var start in adjacency.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(start))
                continue;

            var stack = new Stack<(Guid ModId, Guid[] Targets, int NextTarget)>();
            stack.Push((start, adjacency[start].ToArray(), 0));
            while (stack.TryPop(out var item))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.NextTarget >= item.Targets.Length)
                {
                    order.Add(item.ModId);
                    continue;
                }

                var target = item.Targets[item.NextTarget];
                stack.Push((item.ModId, item.Targets, item.NextTarget + 1));
                if (visited.Add(target))
                {
                    stack.Push((target, adjacency[target].ToArray(), 0));
                }
            }
        }

        visited.Clear();
        var cycles = new List<ModDependencyGraphCycle>();
        for (var index = order.Count - 1; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = order[index];
            if (!visited.Add(start))
                continue;

            var component = new List<Guid>();
            var pending = new Stack<Guid>();
            pending.Push(start);
            while (pending.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                component.Add(current);
                foreach (var source in reverse[current])
                {
                    if (visited.Add(source))
                        pending.Push(source);
                }
            }

            var hasSelfLoop = component.Count == 1
                && adjacency[component[0]].Contains(component[0]);
            if (component.Count > 1 || hasSelfLoop)
            {
                cycles.Add(new ModDependencyGraphCycle
                {
                    ModIds = component.Order().ToArray()
                });
            }
        }

        return cycles;
    }

    private static bool IsDependencyKind(ModDependencyKind kind, bool includeOptional) =>
        kind is ModDependencyKind.Required
            or ModDependencyKind.LoaderVersion
            or ModDependencyKind.LoaderBuild
        || includeOptional && kind == ModDependencyKind.Optional;
}
