using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModLoadOrderService
{
    Task<ModLoadOrderRecord> RefreshAsync(
        Game game,
        CancellationToken cancellationToken = default,
        IReadOnlySet<Guid>? staleIdentityModIds = null);

    Task<ModLoadOrderRecord?> GetAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<ModLoadOrderRecord> EvaluatePlannedAsync(
        Game game,
        IReadOnlyList<Mod> plannedMods,
        CancellationToken cancellationToken = default,
        IReadOnlySet<Guid>? staleIdentityModIds = null);
}
