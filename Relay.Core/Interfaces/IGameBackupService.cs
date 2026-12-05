using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IGameBackupService
{
    Task EnsureGameFolderAsync(
        Game game,
        CancellationToken cancellationToken = default);

    Task<string> BackupOriginalFileAsync(
        Game game,
        string originalPath,
        CancellationToken cancellationToken = default);

    Task<GameBackupFile?> GetVerifiedOriginalBackupAsync(
        Guid gameId,
        string originalPath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyAsync(
        Game game,
        IReadOnlyCollection<string> requiredOriginalPaths,
        CancellationToken cancellationToken = default);
}
