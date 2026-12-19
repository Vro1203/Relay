namespace Relay.Core.Models;

public enum ConnectPlatform
{
    Unknown,
    NexusMods,
    Thunderstore,
    ModIo
}

public enum ConnectSourceStatus
{
    Confirmed,
    Potential,
    Unknown,
    Manual
}

public enum ConnectRecognitionMethod
{
    Unknown,
    EmbeddedPlatformUrl,
    PlatformManifest,
    PlatformApi,
    Manual
}

public enum ConnectPlatformOperationStatus
{
    Succeeded,
    NotConfigured,
    Offline,
    AuthenticationRequired,
    AccessDenied,
    RateLimited,
    NotFound,
    InsufficientEvidence,
    TimedOut,
    InvalidResponse,
    ConnectionFailed
}

public enum ConnectCredentialKind
{
    ApiKey,
    BearerToken
}

public sealed record ConnectSourceEvidence
{
    public required string Kind { get; init; }
    public required string Value { get; init; }
    public ModIdentityConfidence Confidence { get; init; }
}

public sealed record ModConnectSource
{
    public IReadOnlyList<string> SupportedGameNames { get; init; } = [];
    public bool HasCompleteGameEvidence { get; init; }
    public required Guid ModId { get; init; }
    public required Guid GameId { get; init; }
    public ConnectPlatform Platform { get; init; }
    public string? PlatformGameId { get; init; }
    public string? PlatformModId { get; init; }
    public string? PackageId { get; init; }
    public string? Name { get; init; }
    public string? Author { get; init; }
    public string? InstalledVersion { get; init; }
    public string? ModPageUrl { get; init; }
    public string? DownloadedFileId { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? LastUpdatedAt { get; init; }
    public string? LatestChangelog { get; init; }
    public IReadOnlyList<ConnectRemoteFile> Files { get; init; } = [];
    public IReadOnlyList<ConnectRemoteVersion> AvailableVersions { get; init; } = [];
    public IReadOnlyList<string> Dependencies { get; init; } = [];
    public ConnectRecognitionMethod RecognitionMethod { get; init; }
    public ConnectSourceStatus Status { get; init; } = ConnectSourceStatus.Unknown;
    public IReadOnlyList<ConnectSourceEvidence> Evidence { get; init; } = [];
    public DateTimeOffset? LastVerifiedAt { get; init; }
}

public sealed record ConnectRemoteFile
{
    public required string Id { get; init; }
    public string? Name { get; init; }
    public string? Version { get; init; }
    public string? Md5 { get; init; }
    public long? Size { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? Changelog { get; init; }
    public string? Category { get; init; }
    public string? CategoryId { get; init; }
    public string? GroupId { get; init; }
    public bool? IsPrimary { get; init; }
    public bool? IsActive { get; init; }
    public bool? IsDeprecated { get; init; }
    public IReadOnlyList<ConnectRemotePlatform>? Platforms { get; init; }
}

public sealed record ConnectRemotePlatform
{
    public required string Platform { get; init; }
    public required int Status { get; init; }
}

public sealed record ConnectRemoteVersion
{
    public required string Version { get; init; }
    public string? FileId { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    public string? Changelog { get; init; }
    public IReadOnlyList<string> Dependencies { get; init; } = [];
    public bool? IsActive { get; init; }
    public bool? IsDeprecated { get; init; }
}

public sealed record ConnectDownloadProgress(long BytesReceived, long? TotalBytes);

public sealed record ConnectDownloadResult
{
    public required ConnectPlatformOperationStatus Status { get; init; }
    public string? FilePath { get; init; }
    public long? Size { get; init; }
    public string? Sha256 { get; init; }
    public TimeSpan? RetryAfter { get; init; }
    public string? Diagnostic { get; init; }
}

public enum ModUpdateApplyPhase
{
    Preflight,
    Downloading,
    Shield,
    Backup,
    Installing,
    Verifying,
    Completed,
    Failed
}

public enum ModUpdateShieldStatus
{
    Waiting,
    Verifying,
    Verified,
    ThreatDetected,
    Failed
}

public sealed record ModUpdateApplyProgress
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required ModUpdateApplyPhase Phase { get; init; }
    public required string Message { get; init; }
    public double? Progress { get; init; }
    public ModUpdateShieldStatus ShieldStatus { get; init; } = ModUpdateShieldStatus.Waiting;
}

public sealed record ModUpdateApplyResult
{
    public required bool Succeeded { get; init; }
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required string Message { get; init; }
    public ModUpdateShieldStatus ShieldStatus { get; init; } = ModUpdateShieldStatus.Waiting;
    public bool RequiresManualDownload { get; init; }
    public string? OfficialPageUrl { get; init; }
    public bool? RollbackCompleted { get; init; }
}

public sealed record ConnectDetectionInput
{
    public required Guid ModId { get; init; }
    public required Guid GameId { get; init; }
    public required string GameName { get; init; }
    public required string ModName { get; init; }
    public string? ArchivePath { get; init; }
    public string? ArchiveFileName { get; init; }
    public ModIdentity? Identity { get; init; }
    public ModConnectSource? ExistingSource { get; init; }
    public string? RequiredDependencyVersion { get; init; }
}

public sealed record ConnectPlatformLookupResult
{
    public required ConnectPlatform Platform { get; init; }
    public required ConnectPlatformOperationStatus Status { get; init; }
    public IReadOnlyList<ModConnectSource> Sources { get; init; } = [];
    public TimeSpan? RetryAfter { get; init; }
    public string? Diagnostic { get; init; }
    public DateTimeOffset? FetchedAt { get; init; }
    public bool IsStale { get; init; }
    public bool IsPartial { get; init; }
}

public enum SmartDependencyRecognitionStatus
{
    Unknown,
    Potential,
    Confirmed,
    SourceUnavailable,
    LookupFailed
}

public sealed record SmartDependencyMatch
{
    public required string Name { get; init; }
    public string? Author { get; init; }
    public required ConnectPlatform Platform { get; init; }
    public string? RequiredVersion { get; init; }
    public string? CompatibleVersion { get; init; }
    public DateTimeOffset? ReleaseDate { get; init; }
    public string? OfficialPageUrl { get; init; }
    public required SmartDependencyRecognitionStatus RecognitionStatus { get; init; }
    public string? PlatformModId { get; init; }
    public string? PlatformGameId { get; init; }
    public string? PackageId { get; init; }
    public string? Diagnostic { get; init; }
    public string PlatformDisplay => Platform switch
    {
        ConnectPlatform.NexusMods => "NEXUS MODS",
        ConnectPlatform.Thunderstore => "THUNDERSTORE",
        ConnectPlatform.ModIo => "MOD.IO",
        _ => "NIEZNANA PLATFORMA"
    };
    public string RecognitionDisplay => RecognitionStatus switch
    {
        SmartDependencyRecognitionStatus.Confirmed => "Potwierdzony przez RELAY CONNECT",
        SmartDependencyRecognitionStatus.Potential => "Potencjalne dopasowanie",
        SmartDependencyRecognitionStatus.SourceUnavailable => "Nie udało się odnaleźć źródła zależności",
        SmartDependencyRecognitionStatus.LookupFailed => "Nie udało się sprawdzić połączenia API",
        _ => "Źródło nierozpoznane"
    };
    public bool IsConfirmed => RecognitionStatus == SmartDependencyRecognitionStatus.Confirmed;
    public bool CanOpenOfficialPage => IsConfirmed
        && ConnectOfficialPageValidator.TryValidate(
            Platform, PlatformGameId, PlatformModId, PackageId, OfficialPageUrl, out _);
    public string ReleaseDateDisplay => ReleaseDate is { } date
        ? date.LocalDateTime.ToString("d MMMM yyyy")
        : "Data wydania nieznana";
    public string RequiredVersionDisplay => string.IsNullOrWhiteSpace(RequiredVersion)
        ? "Wymagana wersja: nieznana"
        : $"Wymagana wersja: {RequiredVersion}";
    public string CompatibleVersionDisplay => string.IsNullOrWhiteSpace(CompatibleVersion)
        ? "Brak potwierdzanej kompatybilnej wersji"
        : CompatibleVersion!;
}
