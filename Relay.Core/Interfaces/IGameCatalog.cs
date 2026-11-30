using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IGameCatalog
{
    Task<IReadOnlyList<CatalogGame>> SearchAsync(string query, CancellationToken cancellationToken = default);
    Task<int?> GetReleaseYearAsync(string gameId, CancellationToken cancellationToken = default);
}
