namespace Relay.Core.Models;

public enum ModCompatibilityState
{
    NoData,
    Compatible,
    Warning,
    Incompatible
}

public sealed record ModDependencyCheckProgress(int CompletedMods, int TotalMods)
{
    public int Percent => TotalMods <= 0
        ? 100
        : (int)Math.Round(CompletedMods * 100d / TotalMods);
}

public sealed record ModCompatibilityRecord
{
    public required Guid GameId { get; init; }
    public required ModCompatibilityState State { get; init; }
    public required int? Percent { get; init; }
    public required int ActiveMods { get; init; }
    public required int PositivelyVerifiedMods { get; init; }
    public required int UnverifiedMods { get; init; }
    public required string Status { get; init; }
    public required string ColorHex { get; init; }
    public required string SevereIssueSignature { get; init; }
    public required string Snapshot { get; init; }
    public required DateTimeOffset EvaluatedAt { get; init; }
}
