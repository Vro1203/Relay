namespace Relay.Core.Models;

public enum DependencyNotificationSeverity
{
    Unknown,
    Low,
    Medium,
    High
}

public sealed record DependencyNotification
{
    public required string Id { get; init; }
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string GameName { get; init; }
    public required string ModName { get; init; }
    public required DependencyNotificationSeverity Severity { get; init; }
    public ModDependencyCheckResult? Result { get; init; }
    public IReadOnlyList<ModDependencyCheckResult> Results { get; init; } = [];
    public ModLoadOrderIssue? LoadOrderIssue { get; init; }
    public ModConflictCheckFinding? Conflict { get; init; }
    public IReadOnlyList<SmartDependencyMatch> SmartMatches { get; init; } = [];
    public bool IsSearchingDependencies { get; init; }
    public Guid? LookupId { get; init; }
    public bool IsActivationAttempt { get; init; }
    public required bool IsActive { get; init; }
    public required bool IsRead { get; init; }
    public required DateTimeOffset FirstSeenAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}
