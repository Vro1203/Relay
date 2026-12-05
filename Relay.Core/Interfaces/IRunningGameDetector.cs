using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IRunningGameDetector
{
    Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default);
}
