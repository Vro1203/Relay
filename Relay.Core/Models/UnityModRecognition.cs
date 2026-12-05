namespace Relay.Core.Models;

public enum UnityModLoader
{
    Unknown,
    BepInEx,
    MelonLoader
}

public enum UnityModCompatibility
{
    Unknown,
    Compatible,
    Incompatible
}

public enum UnityModRuntime
{
    Unknown,
    Mono,
    IL2CPP
}

public sealed record UnityModRecognition
{
    public UnityModLoader RequiredLoader { get; init; } = UnityModLoader.Unknown;
    public UnityModCompatibility GameCompatibility { get; init; } = UnityModCompatibility.Unknown;
    public UnityModRuntime Runtime { get; init; } = UnityModRuntime.Unknown;
    public UnityModRuntime GameRuntime { get; init; } = UnityModRuntime.Unknown;
    public string? TargetGame { get; init; }
    public IReadOnlyList<string> TargetInstallPaths { get; init; } = [];
    public string? MetadataWarning { get; init; }
}
