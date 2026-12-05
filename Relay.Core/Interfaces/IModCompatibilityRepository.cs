using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModCompatibilityRepository
{
    Task<string> CaptureSnapshotAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);

    Task<ModCompatibilityRecord?> GetAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task SaveAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModCompatibilityRecord record,
        CancellationToken cancellationToken = default);
}
