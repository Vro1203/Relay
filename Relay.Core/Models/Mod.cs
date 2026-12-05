namespace Relay.Core.Models;

public sealed record Mod
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid GameId { get; init; }
    public required string Name { get; init; }
    public string? Version { get; init; }
    public string? ArchivePath { get; init; }
    public long ArchiveSize { get; init; }
    public string Format { get; init; } = "Nieznany";
    public string ModType { get; init; } = "Nierozpoznany";
    public string Status { get; init; } = "NIEZAINSTALOWANY";
    public string? CopiedFilesJson { get; init; }
    public string? BackupFilesJson { get; init; }
    public string? DeploymentFilesJson { get; init; }
    public string DeploymentMethod { get; init; } = "Nieznana";
    public string? ErrorMessage { get; init; }
    public ModIdentity? Identity { get; init; }
    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.UtcNow;
}
