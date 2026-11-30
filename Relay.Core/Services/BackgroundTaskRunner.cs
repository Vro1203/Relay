using Relay.Core.Interfaces;

namespace Relay.Core.Services;

public sealed class BackgroundTaskRunner : IBackgroundTaskRunner
{
    public Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return Task.Run(() => operation(cancellationToken), cancellationToken);
    }
}
