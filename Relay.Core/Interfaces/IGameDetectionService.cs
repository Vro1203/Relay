using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IGameDetectionService
{
    Task<GameDetectionResult> DetectAsync(string path, CancellationToken cancellationToken = default);
    Task<GameDetectionResult?> FindInstalledSteamGameAsync(
        string appId, CancellationToken cancellationToken = default);
}
