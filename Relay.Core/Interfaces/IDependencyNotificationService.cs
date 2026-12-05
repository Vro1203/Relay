using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IDependencyNotificationService
{
    Task<IReadOnlyList<DependencyNotification>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DependencyNotification>> SynchronizeAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DependencyNotification>> SynchronizeLoadOrderAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);
    Task<bool> AcknowledgeAsync(
        string id,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DependencyNotification>> RefreshBackgroundAsync(
        CancellationToken cancellationToken = default);
}
