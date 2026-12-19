using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public sealed record ModWarehouseDeletion(string OriginalPath, string StagedPath);
public sealed record ModWarehouseCommitResult(string? CleanupWarning)
{
    public bool CleanupCompleted => CleanupWarning is null;
}

public interface IModWarehouseService
{
    string ModsDirectory { get; }
    string EnsureGameFolder(Game game);
    string EnsureModFolder(Game game, Mod mod);
    Task<string> StoreArchiveAsync(Game game, Mod mod, string sourceArchivePath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyArchivesAsync(
        Game game,
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken = default);
    Task RestoreArchiveAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken = default);
    Task<bool> VerifyRecoveryCopyAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken = default);
    Task RemoveArchiveAsync(
        Game game,
        Mod mod,
        string archivePath,
        string expectedSha256,
        CancellationToken cancellationToken = default);
    void DeleteMod(Game game, Mod mod);
    ModWarehouseDeletion? StageDeleteMod(Game game, Mod mod);
    void RestoreStagedModDeletion(ModWarehouseDeletion deletion);
    ModWarehouseCommitResult CommitStagedModDeletion(ModWarehouseDeletion deletion);
    Task<IReadOnlyDictionary<Guid, string>> MigrateAsync(
        IReadOnlyCollection<Game> games,
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken = default);
}
