using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public interface IGameIconService
{
    Task<string?> SaveBestIconAsync(
        Guid draftId,
        GameDetectionResult detection,
        CancellationToken cancellationToken = default);

    Task<string> ImportImageAsync(
        Guid draftId,
        string imagePath,
        CancellationToken cancellationToken = default);

    Task<string?> GetSteamBannerAsync(string? appId, CancellationToken cancellationToken = default);

    Task DeleteAsync(string? iconPath, CancellationToken cancellationToken = default);
}
