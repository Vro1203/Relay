namespace Relay.Core.Models;

public enum SmartRepairKind
{
    None,
    RestoreModArchive,
    RedeployMod,
    RepairHardlink,
    ActivateRequiredMod,
    LoaderRepair,
    ConflictReview,
    ManualAction
}
public enum SmartRepairStatus
{
    Ready,
    ManualRequired,
    Blocked,
    InProgress,
    Completed,
    Failed
}

public sealed record SmartRepairPlan
{
    public required Guid Id { get; init; }
    public required Guid GameId { get; init; }
    public required string GameName { get; init; }
    public Guid? ModId { get; init; }
    public string? ModName { get; init; }
    public required string DiagnosticId { get; init; }
    public required SmartRepairKind Kind { get; init; }
    public required SmartRepairStatus Status { get; init; }
    public required string Reason { get; init; }
    public required string Consequences { get; init; }
    public IReadOnlyList<string> ChangedPaths { get; init; } = [];
    public IReadOnlyList<string> ProtectionSteps { get; init; } = [];
    public IReadOnlyList<string> PossibleSolutions { get; init; } = [];
    public bool RequiresUserConfirmation { get; init; } = true;
    public bool CanRollback { get; init; }
}

public sealed record SmartRepairResult
{
    public required Guid PlanId { get; init; }
    public required SmartRepairStatus Status { get; init; }
    public required bool Completed { get; init; }
    public required string Description { get; init; }
    public required IReadOnlyList<string> VerifiedPaths { get; init; }
    public IReadOnlyList<string> RevertedPaths { get; init; } = [];
    public string? FailureReason { get; init; }
    public DateTimeOffset CompletedAt { get; init; } = DateTimeOffset.UtcNow;
}