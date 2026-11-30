namespace Relay.Core.Models;

public sealed record GameDetectionResult
{
    public required string InstallPath { get; init; }
    public required string SuggestedName { get; init; }
    public required string Platform { get; init; }
    public string? ExecutablePath { get; init; }
    public string? Version { get; init; }
    public string? LocalIconPath { get; init; }
    public string? SourceAppId { get; init; }
    public bool IsRecognized { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
}
