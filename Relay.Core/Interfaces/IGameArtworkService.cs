namespace Relay.Core.Interfaces;

public interface IGameArtworkService
{
    Task<string?> GetSteamHeroAsync(string? appId, CancellationToken cancellationToken = default);
}
