namespace Relay.Core.Models;

public sealed record ModConfigurationEntry
{
    public required Guid ModId { get; init; }
    public string? Version { get; init; }
    public required bool IsActive { get; init; }
    public string? ArchiveSha256 { get; init; }
}

public sealed record ModConfigurationSnapshot
{
    public required Guid Id { get; init; }
    public required Guid GameId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required IReadOnlyList<ModConfigurationEntry> Mods { get; init; }
}

public sealed record ModConfigurationRestoreResult
{
    public required bool Success { get; init; }
    public bool? RollbackCompleted { get; init; }
    public string? ErrorMessage { get; init; }
    public IReadOnlyList<Mod> UpdatedMods { get; init; } = [];
}
