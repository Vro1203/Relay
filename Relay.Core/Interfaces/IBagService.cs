using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IBagService
{
    Task<IReadOnlyList<Bag>> GetByGameAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<Bag> CreateAsync(
        Guid gameId,
        string name,
        IReadOnlyCollection<Guid>? modIds = null,
        CancellationToken cancellationToken = default);

    Task<Bag> CreateAsync(
        Guid gameId,
        string name,
        IReadOnlyCollection<BagModSelection> selections,
        CancellationToken cancellationToken = default);

    Task<Bag> UpdateAsync(
        Guid bagId,
        IReadOnlyCollection<Guid> modIds,
        CancellationToken cancellationToken = default);

    Task<Bag> UpdateAsync(
        Guid bagId,
        IReadOnlyCollection<BagModSelection> selections,
        CancellationToken cancellationToken = default);

    Task<Bag> UpdateAsync(
        Guid bagId,
        string name,
        IReadOnlyCollection<BagModSelection> selections,
        CancellationToken cancellationToken = default);

    Task<Bag> RenameAsync(
        Guid bagId,
        string name,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        Guid bagId,
        CancellationToken cancellationToken = default);

    Task SetActiveAsync(
        Guid gameId,
        Guid? bagId,
        CancellationToken cancellationToken = default);

    Task<BagActivationResult> ActivateAsync(
        Guid gameId,
        Guid bagId,
        CancellationToken cancellationToken = default);

    Task<BagActivationResult> DeactivateAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    Task<BagActivationResult> PreflightAsync(
        Guid gameId,
        Guid bagId,
        CancellationToken cancellationToken = default);
}
