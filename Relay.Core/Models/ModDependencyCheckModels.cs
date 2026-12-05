namespace Relay.Core.Models;

public enum ModDependencyCheckStatus
{
    Satisfied,
    Missing,
    Disabled,
    VersionMismatch,
    OptionalMissing,
    Unknown,
    Ambiguous,
    Conflict
}

public sealed record ModDependencyCheckResult
{
    public required Guid GameId { get; init; }
    public required Guid RootModId { get; init; }
    public required Guid DeclaringModId { get; init; }
    public required ModDependencyCheckStatus Status { get; init; }
    public required ModDependencyKind Kind { get; init; }
    public required ModDependencyTargetKind TargetKind { get; init; }
    public string? TargetIdentifier { get; init; }
    public Guid? TargetModId { get; init; }
    public string? RequiredVersion { get; init; }
    public string? ActualVersion { get; init; }
    public ModDependencyVersionConstraintKind VersionConstraintKind { get; init; }
    public required string RawDeclaration { get; init; }
    public required string Source { get; init; }
    public ModIdentityConfidence Confidence { get; init; }
    public ModDependencyAnalysisStatus AnalysisStatus { get; init; }
    public string SourceContentSha256 { get; init; } = string.Empty;
    public DateTimeOffset? AnalyzedAt { get; init; }
    public int Depth { get; init; }
    public required string Reason { get; init; }
    public bool IsProblem { get; init; }
}

public sealed record ModDependencyCheckRecord
{
    public required Guid GameId { get; init; }
    public required Guid SourceModId { get; init; }
    public required DateTimeOffset CheckedAt { get; init; }
    public string Snapshot { get; init; } = string.Empty;
    public IReadOnlyList<ModDependencyCheckResult> Results { get; init; } = [];
    public IReadOnlyList<Guid> CycleModIds { get; init; } = [];
}
