using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IModConfigurationService
{
    Task<ModConfigurationSnapshot> SaveAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    // The caller must already hold the game's operation gate.
    Task<ModConfigurationSnapshot> SaveWithinOperationAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModConfigurationSnapshot>> GetAllAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<ModConfigurationRestoreResult> RestoreAsync(
        Guid gameId,
        Guid snapshotId,
        CancellationToken cancellationToken = default);

    // The caller must already hold the game's operation gate.
    Task<ModConfigurationRestoreResult> RestoreWithinOperationAsync(
        Guid gameId,
        Guid snapshotId,
        CancellationToken cancellationToken = default);

    Task<ModConfigurationRestoreResult> ApplyAsync(
        Guid gameId,
        IReadOnlyDictionary<Guid, bool> desiredStates,
        CancellationToken cancellationToken = default);

    // The caller must already hold the game's operation gate.
    Task<ModConfigurationRestoreResult> ApplyWithinOperationAsync(
        Guid gameId,
        IReadOnlyDictionary<Guid, bool> desiredStates,
        CancellationToken cancellationToken = default);
}
