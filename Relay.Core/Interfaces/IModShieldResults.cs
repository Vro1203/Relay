using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public sealed record ModShieldSummary(int Total, int Clean, int Threats, int Errors, int Unverified)
{
    public int Verified => Total - Unverified;
    public int? Percent => Verified == 0 ? null : (int)Math.Floor(Clean * 100d / Total);
}

public interface IModShieldResults
{
    Task InvalidateAsync(Mod mod, CancellationToken cancellationToken = default);
    Task RecordAsync(Mod mod, RelayShieldScanResult archive, RelayShieldScanResult? work,
        CancellationToken cancellationToken = default);
    Task<ModShieldSummary> GetSummaryAsync(Guid gameId, IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);
}
