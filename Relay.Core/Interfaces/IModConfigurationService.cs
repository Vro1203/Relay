using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModConfigurationService
{
    Task<ModConfigurationSnapshot> SaveAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModConfigurationSnapshot>> GetAllAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<ModConfigurationRestoreResult> RestoreAsync(
        Guid gameId,
        Guid snapshotId,
        CancellationToken cancellationToken = default);
}
