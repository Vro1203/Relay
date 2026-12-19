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
    public bool IsAlreadyInLibrary { get; init; }
    public Mod? ExistingMod { get; init; }
    public bool? RollbackCompleted { get; init; }
    public bool RequiresFileReplacementConfirmation { get; init; }
    public IReadOnlyList<string> ExistingFiles { get; init; } = [];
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
    public ModIdentity? Identity { get; init; }
    public string? CompatibilityMessage { get; init; }
    public UnityModRecognition? UnityRecognition { get; init; }
    public RelayShieldScanResult? ArchiveScan { get; init; }
    public RelayShieldScanResult? ExtractedScan { get; init; }
    public string? StagedWorkDirectory { get; init; }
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
    Task<ModIdentity> AnalyzeIdentityAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken = default);
    bool IsIdentityCurrent(Mod mod);
    Task<ModDeploymentVerificationResult> VerifyDeploymentStateAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default);
    Task<ModDeploymentRecoveryResult> RecoverOrphanedDeploymentAsync(
        Game game,
        Guid orphanModId,
        string destinationPath,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverInterruptedInstallsAsync(
        CancellationToken cancellationToken = default);
    Task<ModImportResult> ImportAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        CancellationToken cancellationToken = default);
    Task<ModImportResult> ImportLoaderPackageAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        Guid modId,
        CancellationToken cancellationToken = default);
    Task<ModImportResult> PrepareUpdateArchiveAsync(
        Game game,
        Mod existingMod,
        string archivePath,
        CancellationToken cancellationToken = default);

    string FindPakDirectory(string installPath);
    string FindGodotModDirectory(string installPath);
    string FindUnityModDirectory(string installPath);
    GodotModLoaderStatus DetectGodotModLoader(string installPath);
    BepInExInstallation DetectBepInEx(string installPath, string? executablePath = null);
    Task<ModImportResult> InstallAsync(
        Mod mod,
        string installPath,
        string? targetDirectory = null,
        CancellationToken cancellationToken = default);
    Task<ModImportResult> InstallAndVerifyAsync(
        Mod mod,
        string installPath,
        Func<CancellationToken, Task> verifyBeforeCommit,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "This mod library implementation does not support verification within an install transaction.");
    Task<ModImportResult> InstallManagedLoaderAsync(
        Mod mod,
        string installPath,
        IReadOnlyCollection<string> confirmedExistingFiles,
        CancellationToken cancellationToken = default);
    Task<ModImportResult> DisableAsync(
        Mod mod,
        CancellationToken cancellationToken = default);
    Task<ModImportResult> WithdrawForSafeScanAsync(
        Mod mod,
        CancellationToken cancellationToken = default);
}
