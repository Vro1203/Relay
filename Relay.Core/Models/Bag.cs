namespace Relay.Core.Models;

public enum BagModState
{
    Available,
    Missing,
    Updated,
    Removed
}

public sealed record BagModEntry
{
    public required Guid ModId { get; init; }
    public required string SavedName { get; init; }
    public string? SavedVersion { get; init; }
    public required bool IsActive { get; init; }
    public int? LoadOrder { get; init; }
    public string? ArchiveSha256 { get; init; }
    public BagModState State { get; init; } = BagModState.Available;
}

public sealed record BagModSelection
{
    public required Guid ModId { get; init; }
    public required bool IsActive { get; init; }
}

public sealed record Bag
{
    public required Guid Id { get; init; }
    public required Guid GameId { get; init; }
    public required string Name { get; init; }
    public bool IsActive { get; init; }
    public bool IsOutOfSync { get; init; }
    public required IReadOnlyList<BagModEntry> Mods { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ModifiedAt { get; init; }
}

public sealed record BagSwitchState
{
    public required Guid GameId { get; init; }
    public Guid? ActiveBagId { get; init; }
    public Guid? PreviousSnapshotId { get; init; }
}

public sealed record BagActivationResult
{
    public required bool Success { get; init; }
    public bool? RollbackCompleted { get; init; }
    public string? ErrorMessage { get; init; }
    public Guid? ActiveBagId { get; init; }
    public IReadOnlyList<BagProtectionIssue> Issues { get; init; } = [];
}

public enum BagProtectionIssueKind
{
    Missing,
    Integrity,
    Version,
    Shield,
    Dependency,
    Conflict,
    LoadOrder,
    Compatibility,
    Operation
}

public sealed record BagProtectionIssue
{
    public required BagProtectionIssueKind Kind { get; init; }
    public required bool IsBlocking { get; init; }
    public required string Message { get; init; }
    public IReadOnlyList<Guid> ModIds { get; init; } = [];
    public string? RecommendedAction { get; init; }
}
