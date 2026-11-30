using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IGameEngineDetector
{
    Task<EngineDetectionResult> DetectAsync(string installPath, CancellationToken cancellationToken = default);
}
