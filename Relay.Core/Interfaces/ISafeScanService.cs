using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface ISafeScanService
{
    event EventHandler<SafeScanProgress>? ProgressChanged;
    Task<SafeScanResult> ScanAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);
    Task<bool> HasPendingRecoveryAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);
    Task RecoverInterruptedSessionsAsync(CancellationToken cancellationToken = default);
}
