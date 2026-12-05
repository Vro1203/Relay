using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModDependencyGraphRepository
{
    Task<ModDependencyGraphSnapshot> GetDependencyGraphSnapshotAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);
}
