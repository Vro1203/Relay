using Relay.Core.Interfaces;

namespace Relay.Infrastructure.Logging;

public sealed class OperationErrorHandler(IOperationLogger logger) : IErrorHandler
{
    public Task HandleAsync(Exception exception, string context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        return logger.WriteAsync("ERROR", $"{context}: {exception}", cancellationToken);
    }
}
