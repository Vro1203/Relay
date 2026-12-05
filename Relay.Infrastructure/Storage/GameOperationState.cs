using System.Collections.Concurrent;
using Relay.Core.Interfaces;

namespace Relay.Infrastructure.Storage;

public sealed class GameOperationState : IGameOperationState
{
    private readonly ConcurrentDictionary<Guid, OperationEntry> _entries = new();

    public IDisposable BeginOperation(Guid gameId)
    {
        var entry = _entries.GetOrAdd(gameId, _ => new OperationEntry());
        lock (entry.Sync)
        {
            entry.ActiveOperations++;
            entry.Version++;
        }

        return new OperationLease(entry);
    }

    public bool TryBeginOperation(Guid gameId, out IDisposable? operation)
    {
        var entry = _entries.GetOrAdd(gameId, _ => new OperationEntry());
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
