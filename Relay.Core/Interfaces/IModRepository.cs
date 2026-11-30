using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModRepository
{
    Task<IReadOnlyList<Mod>> GetByGameAsync(Guid gameId, CancellationToken cancellationToken = default);
    Task UpsertAsync(Mod mod, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
