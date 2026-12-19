using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModCompatibilityService
{
    Task<ModCompatibilityRecord> EvaluateAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks,
        ModLoadOrderRecord? loadOrder,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        ModConflictCheckRecord? conflictCheck = null,
        CancellationToken cancellationToken = default);

    Task<ModCompatibilityRecord> RefreshAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks,
        ModLoadOrderRecord? loadOrder,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        ModConflictCheckRecord? conflictCheck = null,
        CancellationToken cancellationToken = default);

    Task<ModCompatibilityRecord?> GetCurrentAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);
}
