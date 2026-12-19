using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModConflictService
{
    Task<ModConflictSnapshot> RefreshAsync(Guid gameId, CancellationToken cancellationToken = default);
    Task<(ModConflictSnapshot Snapshot, IReadOnlyDictionary<Guid, bool> Activity)> RefreshWithoutPersistingAsync(
        Guid gameId, CancellationToken cancellationToken = default);
    Task<ModConflictSnapshot> RefreshModAsync(Guid gameId, Guid modId, CancellationToken cancellationToken = default);
    Task<ModConflictSnapshot> GetSnapshotAsync(Guid gameId, CancellationToken cancellationToken = default);
    Task RemoveModAsync(Guid gameId, Guid modId, CancellationToken cancellationToken = default);
}
