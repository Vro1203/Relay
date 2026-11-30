using Relay.Core.Models;

namespace Relay.Core.Interfaces;

public sealed record ModDeploymentFile
{
    public Guid GameId { get; init; }
    public Guid ModId { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public required string DestinationPath { get; init; }
    public required string Method { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public long Size { get; init; }
    public DateTimeOffset DeployedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ModImportResult
{
    public Guid ModId { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public required string ArchivePath { get; init; }
    public required long ArchiveSize { get; init; }
    public required string Format { get; init; }
    public required string ModType { get; init; }
    public required string Status { get; init; }
    public required IReadOnlyList<string> CopiedFiles { get; init; }
    public required IReadOnlyList<string> BackupFiles { get; init; }
    public IReadOnlyList<ModDeploymentFile> DeploymentFiles { get; init; } = [];
    public string DeploymentMethod { get; init; } = "Nieznana";
    public string? ErrorMessage { get; init; }
    public RelayShieldScanResult? ArchiveScan { get; init; }
    public RelayShieldScanResult? ExtractedScan { get; init; }
}

public sealed record ModVerificationResult
{
    public required bool IsHealthy { get; init; }
    public required string? ErrorMessage { get; init; }
    public required IReadOnlyList<string> RepairedPaths { get; init; }
}

public interface IModLibraryService
{
    Task<ModVerificationResult> VerifyAsync(
        Mod mod,
        string installPath,
        CancellationToken cancellationToken = default);
    Task<ModImportResult> ImportAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        CancellationToken cancellationToken = default);

    string FindPakDirectory(string installPath);
    string FindGodotModDirectory(string installPath);
    GodotModLoaderStatus DetectGodotModLoader(string installPath);
    Task<ModImportResult> InstallAsync(
        Mod mod,
        string installPath,
        string? targetDirectory = null,
        CancellationToken cancellationToken = default);
    Task<ModImportResult> DisableAsync(
        Mod mod,
        CancellationToken cancellationToken = default);
}
