using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModDependencyCheckService
{
    Task<IReadOnlyList<ModDependencyCheckRecord>> CheckAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModDeploymentVerificationResult deploymentState,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        CancellationToken cancellationToken = default,
        IProgress<ModDependencyCheckProgress>? progress = null);

    Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluateAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModDeploymentVerificationResult deploymentState,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluatePlannedAsync(
        Game game,
        IReadOnlyList<Mod> persistedMods,
        IReadOnlyList<Mod> plannedMods,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModDependencyCheckRecord>> GetResultsAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);
}
