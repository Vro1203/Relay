namespace Relay.Core.Interfaces;

public interface IModInstallTransactionCommitter
{
    Task CommitInstallAsync(
        Guid transactionId,
        Guid gameId,
        Guid modId,
        ModImportResult result,
        CancellationToken cancellationToken = default);
}
