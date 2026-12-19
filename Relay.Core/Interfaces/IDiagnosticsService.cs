using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IDiagnosticsService
{
    Task<DiagnosticEvent> RecordEventAsync(
        DiagnosticEvent diagnostic,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DiagnosticEvent>> GetActiveEventsAsync(
        CancellationToken cancellationToken = default);
    Task<bool> AcknowledgeAsync(string id, CancellationToken cancellationToken = default);
    Task<bool> ResolveAsync(string id, CancellationToken cancellationToken = default);
    Task<DiagnosticsLogScanResult> AnalyzeGameLogsAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks = null,
        ModConflictCheckRecord? conflicts = null,
        ModLoadOrderRecord? loadOrder = null,
        CancellationToken cancellationToken = default);
    Task RecordPerformanceAsync(
        DiagnosticsPerformanceSample sample,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DiagnosticsPerformanceSample>> GetRecentPerformanceAsync(
        int limit = 500,
        CancellationToken cancellationToken = default);
}
