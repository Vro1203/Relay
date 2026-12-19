namespace Relay.Core.Models;

public sealed record BackgroundVerificationIssue
{
    public required Guid GameId { get; init; }
    public required string GameName { get; init; }
    public Guid? ModId { get; init; }
    public string? ModName { get; init; }
    public Guid? BagId { get; init; }
    public string? BagName { get; init; }
    public required string Code { get; init; }
    public required string Path { get; init; }
    public required string Description { get; init; }

    public string Key =>
        $"{GameId:N}|{BagId?.ToString("N") ?? ModId?.ToString("N") ?? "game"}|{Code}|{Path}";
}

public sealed record BackgroundVerificationRunResult
{
    public required IReadOnlyList<BackgroundVerificationIssue> Issues { get; init; }
    public IReadOnlyList<DiagnosticEvent> Diagnostics { get; init; } = [];
    public IReadOnlyDictionary<Guid, ModCompatibilityRecord> CompatibilityResults { get; init; } =
        new Dictionary<Guid, ModCompatibilityRecord>();
}

public sealed record DependencyNotificationRefreshResult
{
    public required IReadOnlyList<DependencyNotification> Notifications { get; init; }
    public required IReadOnlyList<BackgroundVerificationIssue> Issues { get; init; }
}

public sealed record ModDeploymentVerificationResult
{
    public required IReadOnlyList<BackgroundVerificationIssue> Issues { get; init; }
    public required IReadOnlyList<string> RequiredBackupPaths { get; init; }
}

public sealed record ModDeploymentRecoveryResult
{
    public required bool Completed { get; init; }
    public required string Description { get; init; }
}
