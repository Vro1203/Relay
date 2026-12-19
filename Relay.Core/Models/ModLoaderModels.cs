using Relay.Core.Interfaces;

namespace Relay.Core.Models;

public enum ManagedModLoader
{
    BepInEx,
    MelonLoader
}

public sealed record ModLoaderInstallPlan
{
    public required Guid GameId { get; init; }
    public required Guid ModId { get; init; }
    public required ManagedModLoader Loader { get; init; }
    public required string Version { get; init; }
    public required string AssetName { get; init; }
    public required string AssetUrl { get; init; }
    public required string AssetSha256 { get; init; }
    public required long AssetSize { get; init; }
    public required string Runtime { get; init; }
    public required string Architecture { get; init; }
    public required string UnityVersion { get; init; }
    public required bool IsPrerelease { get; init; }
    public required bool ReplacesExistingLoader { get; init; }
}

public sealed record ModLoaderPreparationResult
{
    public required bool IsLoaderMod { get; init; }
    public required ModLoaderInstallPlan? Plan { get; init; }
    public required string? ErrorMessage { get; init; }
}

public sealed record ModLoaderInstallResult
{
    public required bool IsInstalled { get; init; }
    public bool RequiresUserConfirmation { get; init; }
    public required bool RequiresFileReplacementConfirmation { get; init; }
    public IReadOnlyList<string> ExistingFiles { get; init; } = [];
    public ModImportResult? Deployment { get; init; }
    public string? ErrorMessage { get; init; }
}
