namespace Relay.Core.Models;

public enum ModUpdateTransactionState
{
    Prepared,
    Mutating,
    Completed,
    Recovered,
    RecoveryFailed
}

public sealed record ModUpdateTransaction
{
    public required Guid Id { get; init; }
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string ModName { get; init; }
    public required ModUpdateTransactionState State { get; init; }
    public required string BackupDirectory { get; init; }
    public required string OldModJson { get; init; }
    public required string OldSourceJson { get; init; }
    public string? OldArchivePath { get; init; }
    public string? OldArchiveSha256 { get; init; }
    public string? OldWorkDirectory { get; init; }
    public string? OldWorkBackupDirectory { get; init; }
    public string? WorkManifestPath { get; init; }
    public Guid? ConfigurationSnapshotId { get; init; }
    public string BagsSnapshotJson { get; init; } = "[]";
    public string DependencySnapshotJson { get; init; } = "[]";
    public string ConflictSnapshotJson { get; init; } = "null";
    public string LoadOrderSnapshotJson { get; init; } = "null";
    public bool WasActive { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record ModPreviousVersionRestoreAvailability
{
    public required bool IsAvailable { get; init; }
    public string? Version { get; init; }
    public string? Diagnostic { get; init; }
}
