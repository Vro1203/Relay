namespace Relay.Core.Models;

public enum ModIdentityConfidence
{
    Unknown,
    Inferred,
    Confirmed
}

public sealed record ModPluginIdentity
{
    public string? OriginalId { get; init; }
    public string? Name { get; init; }
    public string? Author { get; init; }
    public string? Version { get; init; }
    public string? AssemblyName { get; init; }
    public string MetadataSource { get; init; } = string.Empty;
    public ModIdentityConfidence Confidence { get; init; }
    public IReadOnlyList<string> AssemblyReferences { get; init; } = [];
}

public sealed record ModIdentity
{
    public required Guid RelayModId { get; init; }
    public required Guid GameId { get; init; }
    public string? OriginalId { get; init; }
    public string? Name { get; init; }
    public string? Author { get; init; }
    public string? Version { get; init; }
    public string Engine { get; init; } = "Unknown";
    public string? RequiredModLoader { get; init; }
    public string? Runtime { get; init; }
    public string? SourceOrigin { get; init; }
    public required string ContentSha256 { get; init; }
    public required string ArchiveSha256 { get; init; }
    public required string WorkContentSignature { get; init; }
    public required long AnalyzedArchiveSize { get; init; }
    public required DateTimeOffset AnalyzedArchiveLastWriteUtc { get; init; }
    public string MetadataSource { get; init; } = string.Empty;
    public ModIdentityConfidence Confidence { get; init; }
    public string? MetadataWarning { get; init; }
    public IReadOnlyList<string> SupportedGames { get; init; } = [];
    public IReadOnlyList<ModPluginIdentity> Plugins { get; init; } = [];
    public ModDependencyAnalysis DependencyAnalysis { get; init; } = new();
}
