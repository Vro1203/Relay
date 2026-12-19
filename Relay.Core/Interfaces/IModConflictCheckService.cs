using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModConflictCheckService
{
    Task<ModConflictCheckRecord> CheckAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);

    Task<ModConflictCheckRecord> CheckCurrentContentWithoutPersistingAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);

    Task<ModConflictResolutionPlan> CreateResolutionPlanAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyCollection<Guid>? candidateKeepModIds = null,
        CancellationToken cancellationToken = default);

    Task<ModConflictApplyResult> ApplyResolutionAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        ModConflictResolutionPlan plan,
        CancellationToken cancellationToken = default);
}
