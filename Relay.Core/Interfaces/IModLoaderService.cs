using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModLoaderService
{
    Task<ModLoaderPreparationResult> PrepareInstallAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken = default);

    Task<ModLoaderInstallResult> InstallAsync(
        Game game,
        Mod mod,
        ModLoaderInstallPlan plan,
        IReadOnlyCollection<string> confirmedExistingFiles,
        CancellationToken cancellationToken = default,
        bool installationConfirmed = false);
}
