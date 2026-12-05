namespace Relay.Core.Models;

public sealed record GameBackupFile
{
    public required string Path { get; init; }
    public required string Sha256 { get; init; }
    public required long Size { get; init; }
}
