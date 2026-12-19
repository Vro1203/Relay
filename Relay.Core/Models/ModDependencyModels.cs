namespace Relay.Core.Models;

public enum ModDependencyKind
{
    Required,
    Optional,
    LoadBefore,
    Incompatible,
    GameVersion,
    LoaderVersion,
    GameProcess,
    Game,
    Runtime,
    Platform,
    LoaderBuild,
    LoadPriority,
    Analysis,
    LoadAfter
}

public enum ModDependencyTargetKind
{
    Mod,
    Package,
    Assembly,
    Library,
    Loader,
    Game,
    Process,
    Runtime,
    Platform
}

public enum ModDependencyVersionConstraintKind
{
    Unknown,
    Minimum,
    Exact,
    Range
}

public enum ModDependencyAnalysisStatus
{
    NotAnalyzed,
    ManifestNotFound,
    Succeeded,
    Partial,
    Failed,
    Ambiguous,
    Analyzing,
    NoDependencies,
    Unknown,
    AnalysisFailed
}

public static class ModDependencyAnalysisStatusExtensions
{
    public static bool IsConclusive(this ModDependencyAnalysisStatus status) =>
        status is ModDependencyAnalysisStatus.Succeeded or ModDependencyAnalysisStatus.NoDependencies;
}

public sealed record ModDependencyDeclaration
{
    public required ModDependencyKind Kind { get; init; }
    public required string RawDeclaration { get; init; }
    public string? DeclaringModId { get; init; }
    public string? DeclaringPackageId { get; init; }
    public ModDependencyTargetKind TargetKind { get; init; } = ModDependencyTargetKind.Mod;
    public string? TargetModId { get; init; }
    public string? TargetPackageId { get; init; }
    public string? TargetNamespace { get; init; }
    public string? TargetName { get; init; }
    public string? TargetVersion { get; init; }
    public string? VersionRequirement { get; init; }
    public ModDependencyVersionConstraintKind VersionConstraintKind { get; init; } =
        ModDependencyVersionConstraintKind.Unknown;
    public string? TargetValue { get; init; }
    public required string Source { get; init; }
    public ModIdentityConfidence Confidence { get; init; }
    public bool IsBundledInPackage { get; init; }
    public bool TargetMustLoadBefore { get; init; }
    public bool IsDuplicate { get; init; }
    public bool IsSelfReference { get; init; }
}

public sealed record ModDependencyAnalysis
{
    public ModDependencyAnalysisStatus Status { get; init; } =
        ModDependencyAnalysisStatus.NotAnalyzed;
    public DateTimeOffset? AnalyzedAt { get; init; }
    public int ManifestCount { get; init; }
    public int AssemblyCount { get; init; }
    public IReadOnlyList<ModDependencyDeclaration> Declarations { get; init; } = [];
    public IReadOnlyList<string> Diagnostics { get; init; } = [];
}

public sealed record ModDependencyGraphNode
{
    public required string Key { get; init; }
    public required Guid GameId { get; init; }
    public required ModDependencyTargetKind TargetKind { get; init; }
    public required string TargetIdentifier { get; init; }
    public Guid? RelayModId { get; init; }
    public string? Name { get; init; }
    public string? Version { get; init; }
    public bool IsInLibrary { get; init; }
    public bool IsInstalled { get; init; }
    public bool IsAmbiguous { get; init; }
    public bool IsUnresolved { get; init; }
}

public sealed record ModDependencyGraphEdge
{
    public required Guid GameId { get; init; }
    public required Guid SourceModId { get; init; }
    public string? DeclaringModId { get; init; }
    public string? DeclaringPackageId { get; init; }
    public required string TargetNodeKey { get; init; }
    public string? TargetIdentifier { get; init; }
    public required ModDependencyTargetKind TargetKind { get; init; }
    public Guid? TargetRelayModId { get; init; }
    public bool IsTargetAmbiguous { get; init; }
    public required ModDependencyKind Kind { get; init; }
    public required string RawDeclaration { get; init; }
    public string? TargetVersion { get; init; }
    public string? VersionRequirement { get; init; }
    public ModDependencyVersionConstraintKind VersionConstraintKind { get; init; }
    public string? TargetValue { get; init; }
    public required string Source { get; init; }
    public ModIdentityConfidence Confidence { get; init; }
    public string SourceContentSha256 { get; init; } = string.Empty;
    public DateTimeOffset? AnalyzedAt { get; init; }
    public ModDependencyAnalysisStatus AnalysisStatus { get; init; }
    public bool IsBundledInPackage { get; init; }
    public bool TargetMustLoadBefore { get; init; }
    public bool IsDuplicate { get; init; }
    public bool IsSelfReference { get; init; }
}

public sealed record ModDependencyGraphCycle
{
    public required IReadOnlyList<Guid> ModIds { get; init; }
}

public sealed record ModDependencyGraphSource
{
    public required Guid GameId { get; init; }
    public required Guid SourceModId { get; init; }
    public required string ContentSha256 { get; init; }
    public required ModDependencyAnalysisStatus Status { get; init; }
    public DateTimeOffset? AnalyzedAt { get; init; }
    public IReadOnlyList<string> Diagnostics { get; init; } = [];
}

public sealed record ModDependencyGraphDeclaration
{
    public required Guid GameId { get; init; }
    public required Guid SourceModId { get; init; }
    public required ModDependencyDeclaration Declaration { get; init; }
}

public sealed record ModDependencyGraphSnapshot
{
    public required Guid GameId { get; init; }
    public IReadOnlyList<Mod> Mods { get; init; } = [];
    public IReadOnlyList<ModDependencyGraphSource> Sources { get; init; } = [];
    public IReadOnlyList<ModDependencyGraphDeclaration> Declarations { get; init; } = [];
    public IReadOnlyList<ModConnectSource> ConnectSources { get; init; } = [];
}

public sealed record ModDependencyGraph
{
    public required Guid GameId { get; init; }
    public IReadOnlyList<ModDependencyGraphSource> Sources { get; init; } = [];
    public IReadOnlyList<ModDependencyGraphNode> Nodes { get; init; } = [];
    public IReadOnlyList<ModDependencyGraphEdge> Edges { get; init; } = [];
    public IReadOnlyList<ModDependencyGraphCycle> Cycles { get; init; } = [];
}

public sealed record ModDependencyGraphReachableNode
{
    public required ModDependencyGraphNode Node { get; init; }
    public required int Depth { get; init; }
}

public sealed record ModDependencyGraphTraversal
{
    public IReadOnlyList<ModDependencyGraphReachableNode> Nodes { get; init; } = [];
    public IReadOnlyList<ModDependencyGraphEdge> Edges { get; init; } = [];
}
