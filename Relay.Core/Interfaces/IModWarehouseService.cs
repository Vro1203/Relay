using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public sealed record ModWarehouseDeletion(string OriginalPath, string StagedPath);

public interface IModWarehouseService
{
    string ModsDirectory { get; }
    string EnsureGameFolder(Game game);
    string EnsureModFolder(Game game, Mod mod);
    Task<string> StoreArchiveAsync(Game game, Mod mod, string sourceArchivePath, CancellationToken cancellationToken = default);
    void DeleteMod(Game game, Mod mod);
    ModWarehouseDeletion? StageDeleteMod(Game game, Mod mod);
    void RestoreStagedModDeletion(ModWarehouseDeletion deletion);
    void CommitStagedModDeletion(ModWarehouseDeletion deletion);
    Task<IReadOnlyDictionary<Guid, string>> MigrateAsync(
        IReadOnlyCollection<Game> games,
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken = default);
}
