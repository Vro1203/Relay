namespace Relay.Core.Models;

public sealed record EngineDetectionResult
{
    public required string EngineName { get; init; }
    public required int Score { get; init; }
    public required string Status { get; init; }
    public int UnrealScore { get; init; }
    public int GodotScore { get; init; }
    public int UnityScore { get; init; }
    public string? UnityRuntime { get; init; }
    public string? Architecture { get; init; }
    public string? EngineVersion { get; init; }
    public bool DeepScanRequired { get; init; }
    public string? DetectedExecutablePath { get; init; }
}
