using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Logging;

public sealed class OperationErrorHandler(
    IOperationLogger logger,
    IDiagnosticsService? diagnostics = null) : IErrorHandler
{
    public async Task HandleAsync(Exception exception, string context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        await logger.WriteAsync("ERROR", $"{context}: {exception}", cancellationToken);
        if (diagnostics is null)
            return;

        var kind = context.Contains("sqlite", StringComparison.OrdinalIgnoreCase)
            ? DiagnosticProblemKind.SqliteFailure
            : context.Contains("rollback", StringComparison.OrdinalIgnoreCase)
                ? DiagnosticProblemKind.RollbackFailure
                : context.Contains("backup", StringComparison.OrdinalIgnoreCase)
                    ? DiagnosticProblemKind.BackupFailure
                    : context.Contains("update", StringComparison.OrdinalIgnoreCase)
                        ? DiagnosticProblemKind.UpdateFailure
                        : context.Contains("install", StringComparison.OrdinalIgnoreCase)
                            ? DiagnosticProblemKind.InstallationFailure
                            : context.Contains("connect", StringComparison.OrdinalIgnoreCase)
                                ? DiagnosticProblemKind.ApiFailure
                                : DiagnosticProblemKind.Unknown;
        await diagnostics.RecordEventAsync(new DiagnosticEvent
        {
            Id = string.Empty,
            Kind = kind,
            GameName = "Relay",
            Source = context,
            WhatHappened = $"Operacja „{context}” zakończyła się błędem.",
            Cause = "Dostępny wyjątek przerwał operację; nie ustalono niezależnie jej przyczyny źródłowej.",
            Confidence = DiagnosticCauseConfidence.Unknown,
            Consequences = "Operacja może być niekompletna. Zweryfikuj jej wynik oraz ewentualny stan BACKUP/ROLLBACK.",
            PossibleSolutions = ["Sprawdź szczegóły techniczne i status transakcji przed ponowieniem operacji."],
            IsRecoverable = false,
            TechnicalDetails = exception.ToString()
        }, cancellationToken);
    }
}
