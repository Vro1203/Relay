using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IDependencyNotificationService
{
    Task<IReadOnlyList<DependencyNotification>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DependencyNotification>> SynchronizeAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        CancellationToken cancellationToken = default,
        Guid? activationModId = null,
        bool beginLookup = false);
    Task<IReadOnlyList<DependencyNotification>> EnrichAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        CancellationToken cancellationToken = default,
        Guid? activationModId = null);
    Task<IReadOnlyList<DependencyNotification>> SynchronizeLoadOrderAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DependencyNotification>> SynchronizeConflictAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModConflictCheckRecord record,
        CancellationToken cancellationToken = default);
    Task<bool> AcknowledgeAsync(
        string id,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default);
    Task<DependencyNotificationRefreshResult> RefreshBackgroundAsync(
        CancellationToken cancellationToken = default);
}
