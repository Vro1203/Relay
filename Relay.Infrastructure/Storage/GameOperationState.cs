using System.Collections.Concurrent;
using Relay.Core.Interfaces;

namespace Relay.Infrastructure.Storage;

public sealed class GameOperationState : IGameOperationState
{
    private readonly ConcurrentDictionary<Guid, OperationEntry> _entries = new();

    public IDisposable BeginOperation(Guid gameId)
    {
        var entry = _entries.GetOrAdd(gameId, _ => new OperationEntry());
        VerificationLease? verification;
        lock (entry.Sync)
        {
            entry.ActiveOperations++;
            entry.Version++;
            verification = entry.Verification;
        }
        var operation = new OperationLease(entry);
        try
        {
            verification?.Cancel();
            return operation;
        }
        catch
        {
            operation.Dispose();
            throw;
        }
    }

    public bool TryBeginOperation(Guid gameId, out IDisposable? operation)
    {
        var entry = _entries.GetOrAdd(gameId, _ => new OperationEntry());
        VerificationLease? verification;
        lock (entry.Sync)
        {
            if (entry.ActiveOperations > 0)
            {
                operation = null;
                return false;
            }

            entry.ActiveOperations = 1;
            entry.Version++;
            operation = new OperationLease(entry);
            verification = entry.Verification;
        }
        try
        {
            verification?.Cancel();
            return true;
        }
        catch
        {
            operation.Dispose();
            operation = null;
            throw;
        }
    }

    public bool TryBeginVerification(
        Guid gameId, CancellationToken cancellationToken, out IGameVerificationLease? verification)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = _entries.GetOrAdd(gameId, _ => new OperationEntry());
        lock (entry.Sync)
        {
            if (entry.ActiveOperations > 0 || entry.Verification is not null)
            {
                verification = null;
                return false;
            }
            entry.Verification = new VerificationLease(entry, cancellationToken, entry.Version);
            verification = entry.Verification;
            return true;
        }
    }

    public bool IsOperationInProgress(Guid gameId)
    {
        if (!_entries.TryGetValue(gameId, out var entry))
            return false;
        lock (entry.Sync)
            return entry.ActiveOperations > 0;
    }

    public bool TryGetVerificationVersion(Guid gameId, out long version)
    {
        var entry = _entries.GetOrAdd(gameId, _ => new OperationEntry());
        lock (entry.Sync)
        {
            version = entry.Version;
            return entry.ActiveOperations == 0;
        }
    }

    public bool IsVerificationVersionCurrent(Guid gameId, long version)
    {
        if (!_entries.TryGetValue(gameId, out var entry))
            return version == 0;
        lock (entry.Sync)
            return entry.ActiveOperations == 0 && entry.Version == version;
    }

    private sealed class OperationEntry
    {
        public object Sync { get; } = new();
        public int ActiveOperations { get; set; }
        public long Version { get; set; }
        public VerificationLease? Verification { get; set; }
    }

    private sealed class VerificationLease : IGameVerificationLease
    {
        private readonly object _sync = new();
        private readonly OperationEntry _entry;
        private readonly CancellationTokenSource _cancellation;
        private bool _disposed;
        public long Version { get; }
        public CancellationToken CancellationToken { get; }

        public VerificationLease(OperationEntry entry, CancellationToken parentToken, long version)
        {
            _entry = entry;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            CancellationToken = _cancellation.Token;
            Version = version;
        }

        public void Cancel()
        {
            lock (_sync)
                if (!_disposed)
                    _cancellation.Cancel();
        }

        public void Dispose()
        {
            lock (_entry.Sync)
                if (ReferenceEquals(_entry.Verification, this))
                    _entry.Verification = null;
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _cancellation.Dispose();
            }
        }
    }

    private sealed class OperationLease(OperationEntry entry) : IDisposable
    {
        private OperationEntry? _entry = entry;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _entry, null);
            if (current is null)
                return;
            lock (current.Sync)
            {
                current.ActiveOperations--;
                current.Version++;
            }
        }
    }
}
