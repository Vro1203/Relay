namespace Relay.Core.Models;

public enum ModUpdateStatus
{
    UpToDate,
    UpdateAvailable,
    Unknown,
    Incompatible,
    Unavailable,
    CheckFailed
}

public enum ModUpdateCompatibility
{
    Compatible,
    Incompatible,
    Unknown
}

public sealed record ModUpdateCheckResult
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string SourceSignature { get; init; }
    public string? InstalledVersion { get; init; }
    public ModUpdateStatus Status { get; init; } = ModUpdateStatus.Unknown;
    public string? AvailableVersion { get; init; }
    public string? AvailableFileId { get; init; }
    public DateTimeOffset? AvailableAt { get; init; }
    public string? Changelog { get; init; }
    public string? UpdateUrl { get; init; }
    public ModUpdateCompatibility GameCompatibility { get; init; } = ModUpdateCompatibility.Unknown;
    public ModUpdateCompatibility LoaderCompatibility { get; init; } = ModUpdateCompatibility.Unknown;
    public string? Diagnostic { get; init; }
    public DateTimeOffset LastAttemptAt { get; init; }
    public DateTimeOffset? LastSuccessfulCheckAt { get; init; }
}

public sealed record ModUpdateNotification
{
    public required string Id { get; init; }
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string GameName { get; init; }
    public required string ModName { get; init; }
    public string? Author { get; init; }
    public required ConnectPlatform Platform { get; init; }
    public required string SourceSignature { get; init; }
    public required string InstalledVersion { get; init; }
    public required string AvailableVersion { get; init; }
    public string? AvailableFileId { get; init; }
    public DateTimeOffset? AvailableAt { get; init; }
    public string? Changelog { get; init; }
    public string? UpdateUrl { get; init; }
    public ModUpdateStatus Status { get; init; } = ModUpdateStatus.UpdateAvailable;
    public ModUpdateCompatibility GameCompatibility { get; init; } = ModUpdateCompatibility.Unknown;
    public ModUpdateCompatibility LoaderCompatibility { get; init; } = ModUpdateCompatibility.Unknown;
    public string? Diagnostic { get; init; }
    public bool IsActive { get; init; } = true;
    public bool IsRead { get; init; }
    public DateTimeOffset FirstSeenAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}
