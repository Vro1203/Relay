namespace Relay.Core.Interfaces;

public interface IOperationLogger
{
    Task WriteAsync(string level, string message, CancellationToken cancellationToken = default);
}
