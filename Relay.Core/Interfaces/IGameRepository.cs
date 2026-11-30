using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IGameRepository
{
    Task<IReadOnlyList<Game>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<bool> IsInstallPathInUseAsync(
        string installPath,
        Guid? exceptGameId = null,
        CancellationToken cancellationToken = default);
    Task UpsertAsync(Game game, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
