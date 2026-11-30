namespace Relay.Core.Interfaces;

public interface IBackgroundTaskRunner
{
    Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default);
}
