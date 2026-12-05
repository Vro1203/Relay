using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModLoadOrderRepository
{
    Task<ModLoadOrderRecord?> GetAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task SaveAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModLoadOrderRecord record,
        CancellationToken cancellationToken = default);
}
