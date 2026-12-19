namespace Relay.Core.Models;

public enum DiagnosticProblemKind
{
    InstallationFailure,
    ActivationFailure,
    UpdateFailure,
    MissingFile,
    CorruptFile,
    PluginLoadFailure,
    LoaderFailure,
    SqliteFailure,
    ApiFailure,
    BackupFailure,
    RollbackFailure,
    BackgroundVerificationFailure,
    GameLogError,
    LongRunningOperation,
    Unknown
}

public enum DiagnosticCauseConfidence
{
    Confirmed,
    Probable,
    Unknown
}

public sealed record DiagnosticEvidence
{
    public required string Source { get; init; }
    public required string Description { get; init; }
    public string? Path { get; init; }
    public string? TechnicalDetails { get; init; }
}

public sealed record DiagnosticEvent
{
    public required string Id { get; init; }
    public required DiagnosticProblemKind Kind { get; init; }
    public Guid? GameId { get; init; }
    public required string GameName { get; init; }
    public IReadOnlyList<Guid> ModIds { get; init; } = [];
    public IReadOnlyList<string> ModNames { get; init; } = [];
    public required string Source { get; init; }
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    public required string WhatHappened { get; init; }
    public required string Cause { get; init; }
    public DiagnosticCauseConfidence Confidence { get; init; } = DiagnosticCauseConfidence.Unknown;
    public required string Consequences { get; init; }
    public IReadOnlyList<DiagnosticEvidence> Evidence { get; init; } = [];
    public IReadOnlyList<string> PossibleSolutions { get; init; } = [];
    public bool IsRecoverable { get; init; }
    public string TechnicalDetails { get; init; } = string.Empty;
    public bool IsRead { get; init; }
    public DateTimeOffset FirstSeenAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string ApplicationVersion { get; init; } = RelayApplicationInfo.Version;
    public string BuildConfiguration { get; init; } = RelayApplicationInfo.BuildConfiguration;
}

public sealed record DiagnosticsPerformanceSample
{
    public required string Operation { get; init; }
    public string? Stage { get; init; }
    public Guid? GameId { get; init; }
    public string? GameName { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required double DurationMilliseconds { get; init; }
    public double? LockWaitMilliseconds { get; init; }
    public int? ApiRequestCount { get; init; }
    public int? RepeatedAnalysisCount { get; init; }
    public long? DiskBytesRead { get; init; }
    public long? DiskBytesWritten { get; init; }
    public long? ProcessCpuMilliseconds { get; init; }
    public long? WorkingSetBytes { get; init; }
}

public sealed record DiagnosticsLogScanResult
{
    public IReadOnlyList<DiagnosticEvent> Events { get; init; } = [];
    public int FilesScanned { get; init; }
    public long BytesRead { get; init; }
}
