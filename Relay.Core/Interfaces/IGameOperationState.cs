namespace Relay.Core.Interfaces;

public interface IGameOperationState
{
    IDisposable BeginOperation(Guid gameId);
    bool TryBeginOperation(Guid gameId, out IDisposable? operation);
    bool TryBeginVerification(Guid gameId, CancellationToken cancellationToken, out IGameVerificationLease? verification);
    bool IsOperationInProgress(Guid gameId);
    bool TryGetVerificationVersion(Guid gameId, out long version);
    bool IsVerificationVersionCurrent(Guid gameId, long version);
}

public interface IGameVerificationLease : IDisposable
{
    long Version { get; }
    CancellationToken CancellationToken { get; }
}
