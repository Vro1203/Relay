namespace Relay.Core.Models;

public sealed record ModInstallRecoveryResult
{
    public required Guid TransactionId { get; init; }
    public required Guid GameId { get; init; }
    public required string ModName { get; init; }
    public required bool RollbackCompleted { get; init; }
    public required string Description { get; init; }
}

public sealed class ModInstallationException : IOException
{
    public ModInstallationException(
        string modName,
        string failureReason,
        bool rollbackCompleted,
        string? rollbackFailure,
        Exception? innerException = null)
        : base(BuildMessage(modName, failureReason, rollbackCompleted, rollbackFailure), innerException)
    {
        ModName = modName;
        FailureReason = failureReason;
        RollbackCompleted = rollbackCompleted;
        RollbackFailure = rollbackFailure;
    }

    public string ModName { get; }
    public string FailureReason { get; }
    public bool RollbackCompleted { get; }
    public string? RollbackFailure { get; }

    private static string BuildMessage(
        string modName,
        string failureReason,
        bool rollbackCompleted,
        string? rollbackFailure)
    {
        var rollbackStatus = rollbackCompleted
            ? "Wszystkie możliwe zmiany cofnięto i przywrócono poprzedni stan plików."
            : $"Przywracanie zostało zablokowane; pliki wymagają ręcznej kontroli. {rollbackFailure}";
        return $"Instalacja moda „{modName}” nie powiodła się. Przyczyna: {failureReason} "
            + rollbackStatus;
    }
}
