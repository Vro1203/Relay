using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModDependencyGraphService
{
    Task<ModDependencyGraph> GetGraphAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<ModDependencyGraph> GetGraphForPlannedModsAsync(
        Guid gameId,
        IReadOnlyList<Mod> plannedMods,
        CancellationToken cancellationToken = default);

    Task<ModDependencyGraphTraversal> GetDependenciesAsync(
        Guid gameId,
        Guid modId,
        bool includeIndirect = true,
        bool includeOptional = true,
        CancellationToken cancellationToken = default);

    Task<ModDependencyGraphTraversal> GetDependentsAsync(
        Guid gameId,
        Guid modId,
        bool includeIndirect = true,
        bool includeOptional = true,
        CancellationToken cancellationToken = default);

    Task<ModDependencyGraphTraversal> GetDependentsAsync(
        Guid gameId,
        ModDependencyTargetKind targetKind,
        string targetIdentifier,
        bool includeIndirect = true,
        bool includeOptional = true,
        CancellationToken cancellationToken = default);
}
