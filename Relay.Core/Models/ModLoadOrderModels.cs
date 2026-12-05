namespace Relay.Core.Models;

public enum ModLoadOrderStatus
{
    Ordered,
    Invalid,
    Cyclic,
    Conflicting,
    Undetermined,
    NotRequired,
    Unsupported
}

public enum ModLoadOrderIssueKind
{
    DependencyCycle,
    ConflictingRequirements,
    InvalidOrder,
    CannotDetermine
}

public enum ModLoadOrderConstraintKind
{
    RequiredDependency,
    OptionalDependency,
    LoadBefore,
    LoadAfter,
    LoaderPriority
}

public sealed record ModLoadOrderConstraint
{
    public required Guid BeforeModId { get; init; }
    public required Guid AfterModId { get; init; }
    public required Guid DeclaringModId { get; init; }
    public required ModLoadOrderConstraintKind Kind { get; init; }
    public required string Source { get; init; }
    public required string RawDeclaration { get; init; }
    public ModIdentityConfidence Confidence { get; init; }
}

public sealed record ModLoadOrderIssue
{
    public required string Id { get; init; }
    public required ModLoadOrderIssueKind Kind { get; init; }
    public IReadOnlyList<Guid> ModIds { get; init; } = [];
    public IReadOnlyList<string> ModNames { get; init; } = [];
    public required string Reason { get; init; }
    public required string Action { get; init; }
}

public sealed record ModLoadOrderRecord
{
    public const int CurrentEvaluationVersion = 2;
    public int EvaluationVersion { get; init; }
    public required Guid GameId { get; init; }
    public required string Engine { get; init; }
    public required ModLoadOrderStatus Status { get; init; }
    public IReadOnlyList<Guid> PredictedModIds { get; init; } = [];
    public IReadOnlyList<Guid> UnorderedModIds { get; init; } = [];
    public IReadOnlyList<ModLoadOrderConstraint> Constraints { get; init; } = [];
    public IReadOnlyList<ModLoadOrderIssue> Issues { get; init; } = [];
    public required string Snapshot { get; init; }
    public required DateTimeOffset EvaluatedAt { get; init; }
    public IReadOnlyList<Guid>? ActualModIds { get; init; }
    public bool WasAppliedToLoader { get; init; }
}
