using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IBackgroundVerificationService
{
    Task<BackgroundVerificationRunResult> VerifyAsync(
        CancellationToken cancellationToken = default);
}
