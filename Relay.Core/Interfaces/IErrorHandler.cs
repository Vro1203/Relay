namespace Relay.Core.Interfaces;

public interface IErrorHandler
{
    Task HandleAsync(Exception exception, string context, CancellationToken cancellationToken = default);
}
