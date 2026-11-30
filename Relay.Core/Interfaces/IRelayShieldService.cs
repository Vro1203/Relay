using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IRelayShieldService
{
    event EventHandler<RelayShieldProgress>? ProgressChanged;
    void ReportProgress(int percent, string phase, string description);
    Task<RelayShieldStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<RelayShieldScanResult> ScanAsync(
        string path,
        CancellationToken cancellationToken = default,
        Guid? gameId = null,
        Guid? modId = null);
    Task<IReadOnlyList<RelayShieldScanResult>> GetHistoryAsync(
        int limit = 100,
        CancellationToken cancellationToken = default);
}
