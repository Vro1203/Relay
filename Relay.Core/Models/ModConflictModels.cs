namespace Relay.Core.Models;

public enum ModConflictState
{
    NoConflict,
    FileConflict,
    SharedFile,
    PotentialConflict,
    DeclaredConflict,
    Unknown,
    NotAnalyzed
}

public enum ModConflictSeverity
{
    Critical,
    Major,
    Medium,
    Minor,
    Unknown
}

public enum ModConflictScope
{
    Current,
    Potential,
    Mixed
}

public enum ModConflictConfidence
{
    Unknown,
    Low,
    Medium,
    High
}

public sealed record ModFileIndexEntry
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public string? ModVersion { get; init; }
    public required string SourcePath { get; init; }
    public required string DestinationPath { get; init; }
    public required string FileName { get; init; }
    public required string Extension { get; init; }
    public long Size { get; init; }
    public string? Sha256 { get; init; }
    public string Engine { get; init; } = "Unknown";
    public string Loader { get; init; } = "Unknown";
    public bool IsActive { get; init; }
    public IReadOnlyList<Guid> Owners { get; init; } = [];
    public DateTimeOffset IndexedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ModConflictEdge
{
    public required Guid Id { get; init; }
    public required Guid GameId { get; init; }
    public IReadOnlyList<Guid> ModIds { get; init; } = [];
    public required ModConflictState State { get; init; }
    public required string Reason { get; init; }
    public IReadOnlyList<string> ProblemPaths { get; init; } = [];
    public required ModConflictSeverity Severity { get; init; }
    public required ModConflictConfidence Confidence { get; init; }
    public required string Source { get; init; }
    public IReadOnlyList<string> Evidence { get; init; } = [];
    public required ModConflictScope Scope { get; init; }
    public required ModConflictState Status { get; init; }
    public DateTimeOffset VerifiedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ModConflictSnapshot
{
    public required Guid GameId { get; init; }
    public IReadOnlyList<ModFileIndexEntry> Files { get; init; } = [];
    public IReadOnlyList<ModConflictEdge> Edges { get; init; } = [];
}

public sealed record ModGodotResourceIndexEntry
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string SourcePath { get; init; }
    public required string ResourcePath { get; init; }
    public required string ResourceType { get; init; }
    public long Size { get; init; }
    public string? Sha256 { get; init; }
    public ModConflictState AnalysisStatus { get; init; } = ModConflictState.NotAnalyzed;
    public string? FormatVersion { get; init; }
}

public sealed record ModGodotScriptIndexEntry
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string ScriptPath { get; init; }
    public required string FunctionName { get; init; }
    public required string InteractionKind { get; init; }
    public string? TargetClass { get; init; }
    public required string SourcePath { get; init; }
    public ModConflictState AnalysisStatus { get; init; } = ModConflictState.NotAnalyzed;
}

public sealed record ModUnrealResourceIndexEntry
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string SourcePath { get; init; }
    public required string ResourcePath { get; init; }
    public required string ResourceType { get; init; }
    public long Size { get; init; }
    public string? Sha256 { get; init; }
    public required string PackageKind { get; init; }
    public string? FormatVersion { get; init; }
    public string? MountPoint { get; init; }
    public ModConflictState AnalysisStatus { get; init; } = ModConflictState.NotAnalyzed;
}

public sealed record ModUnityAssemblyIndexEntry
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string SourcePath { get; init; }
    public required string AssemblyName { get; init; }
    public string? AssemblyVersion { get; init; }
    public string? PluginId { get; init; }
    public string? Sha256 { get; init; }
    public string? Runtime { get; init; }
    public string? Loader { get; init; }
    public string? Architecture { get; init; }
    public ModConflictState AnalysisStatus { get; init; } = ModConflictState.NotAnalyzed;
}

public sealed record ModUnityHarmonyIndexEntry
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string SourcePath { get; init; }
    public string? TargetType { get; init; }
    public string? TargetMethod { get; init; }
    public string? Signature { get; init; }
    public required string PatchKind { get; init; }
    public int? Priority { get; init; }
    public IReadOnlyList<string> Before { get; init; } = [];
    public IReadOnlyList<string> After { get; init; } = [];
    public ModConflictState AnalysisStatus { get; init; } = ModConflictState.NotAnalyzed;
}

public sealed record ModUnityAssetIndexEntry
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string SourcePath { get; init; }
    public required string AssetPath { get; init; }
    public required string AssetType { get; init; }
    public long Size { get; init; }
    public string? Sha256 { get; init; }
    public ModConflictState AnalysisStatus { get; init; } = ModConflictState.NotAnalyzed;
}

public enum ModConflictCheckStatus
{
    Clean,
    Confirmed,
    Potential,
    Unknown,
    NotAnalyzed,
    AnalysisFailed
}

public sealed record ModConflictCheckFinding
{
    public required Guid EdgeId { get; init; }
    public IReadOnlyList<Guid> ModIds { get; init; } = [];
    public required ModConflictState State { get; init; }
    public required string Reason { get; init; }
    public IReadOnlyList<string> ProblemPaths { get; init; } = [];
    public required ModConflictSeverity Severity { get; init; }
    public required ModConflictConfidence Confidence { get; init; }
    public required string Source { get; init; }
    public IReadOnlyList<string> Evidence { get; init; } = [];
    public required ModConflictScope Scope { get; init; }
    public required bool IsActiveConflict { get; init; }
}

public sealed record ModConflictCheckRecord
{
    public required Guid GameId { get; init; }
    public required ModConflictCheckStatus Status { get; init; }
    public IReadOnlyList<ModConflictCheckFinding> Findings { get; init; } = [];
    public required DateTimeOffset CheckedAt { get; init; }
    public required string Snapshot { get; init; }
}

public sealed record ModConflictRecommendation
{
    public required Guid ModId { get; init; }
    public required string ModName { get; init; }
    public string? Version { get; init; }
    public required bool IsRecommended { get; init; }
    public required string Reason { get; init; }
    public required int DependentActiveModCount { get; init; }
    public required int ConfirmedConflictCount { get; init; }
    public required int PotentialConflictCount { get; init; }
}

public sealed record ModConflictResolutionPlan
{
    public required Guid GameId { get; init; }
    public required Guid KeepModId { get; init; }
    public IReadOnlyList<Guid> DisableModIds { get; init; } = [];
    public IReadOnlyList<Guid> RemainingConflictModIds { get; init; } = [];
    public IReadOnlyList<ModConflictRecommendation> Recommendations { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public required bool RequiresUserConfirmation { get; init; }
}

public sealed record ModConflictApplyResult
{
    public required bool Applied { get; init; }
    public required bool Verified { get; init; }
    public IReadOnlyList<Guid> DisabledModIds { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
}
