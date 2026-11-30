namespace Relay.Core.Models;

public enum GodotModLoaderStatus
{
    BrakPotwierdzenia,
    Wbudowany,
    Zewnetrzny
}

public sealed record Game
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public required string InstallPath { get; init; }
    public string Platform { get; init; } = "Nieznana";
    public string? IconPath { get; init; }
    public string? Version { get; init; }
    public string? ExecutablePath { get; init; }
    public string? SourceAppId { get; init; }
    public string? ProfileId { get; init; }
    public string EngineName { get; init; } = "Nieznany";
    public int EngineScore { get; init; }
    public string EngineStatus { get; init; } = "NK";
    public int ModCount { get; init; }
    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.UtcNow;
}
