using System.Diagnostics;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

internal static class DiagnosticsPerformanceTracker
{
    private static readonly TimeSpan LongOperationThreshold = TimeSpan.FromSeconds(60);

    public static async Task<T> MeasureAsync<T>(
        IDiagnosticsService? diagnostics,
        IOperationLogger? logger,
        string operationName,
        string stage,
        Game? game,
        Func<Task<T>> operation,
        CancellationToken cancellationToken,
        int? apiRequestCount = null,
        int? repeatedAnalysisCount = null,
        Guid? gameIdOverride = null,
        string? gameNameOverride = null,
        Func<int?>? apiRequestCountProvider = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (diagnostics is null)
            return await operation();

        var startedAt = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        try
        {
            return await operation();
        }
        finally
        {
            timer.Stop();
            var cpuMilliseconds = Math.Max(
                0,
                (long)(process.TotalProcessorTime - cpuBefore).TotalMilliseconds);
            try
            {
                await diagnostics.RecordPerformanceAsync(new DiagnosticsPerformanceSample
                {
                    Operation = operationName,
                    Stage = stage,
                    GameId = game?.Id ?? gameIdOverride,
                    GameName = game?.Name ?? gameNameOverride,
                    StartedAt = startedAt,
                    DurationMilliseconds = timer.Elapsed.TotalMilliseconds,
                    ApiRequestCount = apiRequestCountProvider?.Invoke() ?? apiRequestCount,
                    RepeatedAnalysisCount = repeatedAnalysisCount,
                    ProcessCpuMilliseconds = cpuMilliseconds,
                    WorkingSetBytes = process.WorkingSet64
                }, CancellationToken.None);

                if (timer.Elapsed >= LongOperationThreshold)
                {
                    await diagnostics.RecordEventAsync(new DiagnosticEvent
                    {
                        Id = string.Empty,
                        Kind = DiagnosticProblemKind.LongRunningOperation,
                        GameId = game?.Id ?? gameIdOverride,
                        GameName = game?.Name ?? gameNameOverride ?? "Relay",
                        Source = $"{operationName} / {stage}",
                        WhatHappened = $"Operacja „{operationName}” trwała {timer.Elapsed.TotalSeconds:F0} s.",
                        Cause = "Przekroczono próg czasu obserwacji; sam czas nie potwierdza zakleszczenia ani błędu.",
                        Confidence = DiagnosticCauseConfidence.Unknown,
                        Consequences = "Operacja mogła opóźnić inne działania; wynik jej pracy należy sprawdzić w źródłowym mechanizmie.",
                        PossibleSolutions = ["Sprawdź postęp i logi operacji. Nie zamykaj Relay ani nie przerywaj transakcji, jeśli stan plików jest nieznany."],
                        IsRecoverable = false,
                        TechnicalDetails = $"ElapsedMilliseconds={timer.Elapsed.TotalMilliseconds:F0}; CPU milliseconds={cpuMilliseconds}."
                    }, CancellationToken.None);
                }
            }
            catch (Exception diagnosticsException)
            {
                if (logger is null)
                    throw;
                await logger.WriteAsync(
                    "ERROR",
                    $"Failed to persist performance diagnostics for {operationName}/{stage}: {diagnosticsException}",
                    CancellationToken.None);
            }
        }
    }
}
