using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface ISmartRepairService
{
    Task<SmartRepairPlan> PlanAsync(
        DiagnosticEvent diagnostic,
        CancellationToken cancellationToken = default);
    Task<SmartRepairResult> ApplyAsync(
        SmartRepairPlan plan,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SmartRepairResult>> GetHistoryAsync(
        int limit = 500,
        CancellationToken cancellationToken = default);
}
