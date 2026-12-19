using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModUpdateTransactionRepository
{
    Task SaveAsync(
        ModUpdateTransaction transaction,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModUpdateTransaction>> GetPendingAsync(
        CancellationToken cancellationToken = default);

    Task<ModUpdateTransaction?> GetLatestCompletedAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default);
}
