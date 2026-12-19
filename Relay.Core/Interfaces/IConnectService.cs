using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IConnectPlatformAdapter
{
    ConnectPlatform Platform { get; }
    Task<ConnectPlatformLookupResult> FindMatchesAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken = default);
}

public interface IConnectDownloadAdapter : IConnectPlatformAdapter
{
    Task<ConnectDownloadResult> DownloadFileAsync(
        ModConnectSource source,
        string fileId,
        string version,
        string destinationPath,
        IProgress<ConnectDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IModUpdateDownloadService
{
    Task<ConnectDownloadResult> DownloadAsync(
        ModConnectSource source,
        string fileId,
        string version,
        string destinationPath,
        IProgress<ConnectDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface INexusModsConnectAdapter : IConnectPlatformAdapter
{
    Task<IReadOnlyList<ConnectPlatformLookupResult>> FindMatchesAsync(
        IReadOnlyCollection<ConnectDetectionInput> inputs,
        CancellationToken cancellationToken = default);
}

public interface IConnectCredentialLease : IDisposable
{
    ConnectCredentialKind Kind { get; }
    ReadOnlyMemory<char> Secret { get; }
}

public interface IConnectCredentialProvider
{
    ValueTask<IConnectCredentialLease?> AcquireAsync(
        ConnectPlatform platform,
        ConnectCredentialKind kind = ConnectCredentialKind.ApiKey,
        CancellationToken cancellationToken = default);
}

public interface IModConnectSourceRepository
{
    Task<ModConnectSource?> GetAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModConnectSource>> GetSourcesByGameAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task SetManualSourceAsync(
        ModConnectSource source,
        CancellationToken cancellationToken = default);

    Task<bool> SaveVerifiedSourceAsync(
        ModConnectSource source,
        CancellationToken cancellationToken = default);
}

public interface IConnectService
{
    Task<ModConnectSource?> GetSourceAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConnectDetectionInput>> GetDetectionInputsAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConnectPlatformLookupResult>> FindMatchesAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConnectPlatformLookupResult>> FindDependencyMatchesAsync(
        ModDependencyCheckResult result,
        string? targetIdentifier,
        string? gameName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConnectPlatformLookupResult>> FindNexusBatchMatchesAsync(
        IReadOnlyCollection<ConnectDetectionInput> inputs,
        CancellationToken cancellationToken = default);

    Task<ConnectPlatformLookupResult> RefreshSourceAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken = default);

    Task SetManualSourceAsync(
        ModConnectSource source,
        CancellationToken cancellationToken = default);
}

public interface ISmartDependencyFinder
{
    Task<IReadOnlyList<SmartDependencyMatch>> FindAsync(
        ModDependencyCheckResult result,
        string? gameName,
        CancellationToken cancellationToken = default);
}

public interface IGameMismatchEvidence
{
    Task<string?> GetCachedMismatchAsync(
        Game game, Mod mod, CancellationToken cancellationToken = default);
}

public interface IModUpdateDetectionRepository
{
    Task BeginApplicationSessionAsync(CancellationToken cancellationToken = default);

    Task<ModUpdateCheckResult?> GetAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModUpdateNotification>> GetActiveNotificationsAsync(
        CancellationToken cancellationToken = default);

    Task SaveAsync(
        ModUpdateCheckResult result,
        ModUpdateNotification? notification,
        CancellationToken cancellationToken = default);

    Task<bool> MarkNotificationReadAsync(
        string notificationId,
        CancellationToken cancellationToken = default);

    Task InvalidateAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default);
}

public interface IModUpdateDetectionService
{
    Task BeginApplicationSessionAsync(CancellationToken cancellationToken = default);

    Task<ModUpdateCheckResult> CheckModAsync(
        Guid gameId,
        Guid modId,
        bool force = false,
        CancellationToken cancellationToken = default);

    Task CheckDueAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModUpdateNotification>> GetActiveNotificationsAsync(
        CancellationToken cancellationToken = default);

    Task<bool> MarkNotificationReadAsync(
        string notificationId,
        CancellationToken cancellationToken = default);

    Task InvalidateAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default);
}

public interface IModUpdateApplyService
{
    Task<ModUpdateApplyResult> ApplyAsync(
        ModUpdateNotification update,
        string? manuallySelectedArchivePath = null,
        IProgress<ModUpdateApplyProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverInterruptedUpdatesAsync(
        CancellationToken cancellationToken = default);

    Task<ModPreviousVersionRestoreAvailability> GetPreviousVersionRestoreAvailabilityAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default);

    Task<ModInstallRecoveryResult> RestorePreviousVersionAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default);
}
