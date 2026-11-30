namespace Relay.Core.Models;

public sealed record CatalogGame(string Id, string Name, string Source)
{
    public string? TinyImageUrl { get; init; }
    public int? ReleaseYear { get; init; }
}
