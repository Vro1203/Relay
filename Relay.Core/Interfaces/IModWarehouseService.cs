using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModWarehouseService
{
    string ModsDirectory { get; }
    string EnsureGameFolder(Game game);
    string EnsureModFolder(Game game, Mod mod);
    Task<string> StoreArchiveAsync(Game game, Mod mod, string sourceArchivePath, CancellationToken cancellationToken = default);
    void DeleteMod(Game game, Mod mod);
    Task<IReadOnlyDictionary<Guid, string>> MigrateAsync(
        IReadOnlyCollection<Game> games,
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken = default);
}
