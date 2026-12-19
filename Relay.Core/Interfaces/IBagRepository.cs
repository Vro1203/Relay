using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IBagRepository
{
    Task<IReadOnlyList<Bag>> GetByGameAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<Bag?> GetAsync(
        Guid bagId,
        CancellationToken cancellationToken = default);

    Task<Bag> UpsertAsync(
        Bag bag,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        Guid bagId,
        CancellationToken cancellationToken = default);

    Task SetActiveAsync(
        Guid gameId,
        Guid? bagId,
        CancellationToken cancellationToken = default);

    Task<BagSwitchState?> GetSwitchStateAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task SaveSwitchStateAsync(
        Guid gameId,
        Guid? activeBagId,
        Guid? previousSnapshotId,
        CancellationToken cancellationToken = default);

    Task SetActiveStateAsync(
        Guid gameId,
        Guid? bagId,
        Guid? previousSnapshotId,
        CancellationToken cancellationToken = default);

    Task RefreshStatesAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);
}
