namespace Relay.Core.Models;

public sealed record RelayShieldProgress(
    int Percent,
    string Phase,
    string Description);

public sealed record RelayShieldStatus
{
    public bool IsAvailable { get; init; }
    public bool IsEnabled { get; init; }
    public bool IsRealTimeProtectionEnabled { get; init; }
    public string MpCmdRunPath { get; init; } = string.Empty;
    public string AntivirusSignatureVersion { get; init; } = string.Empty;
    public string? EngineVersion { get; init; }
    public string? PlatformVersion { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record RelayShieldScanResult
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? GameId { get; init; }
    public Guid? ModId { get; init; }
    public required string TargetPath { get; init; }
    public required string TargetName { get; init; }
    public required string Status { get; init; }
    public required int ExitCode { get; init; }
    public required string Output { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public string? AntivirusSignatureVersion { get; init; }
    public IReadOnlyList<string> DetectedThreats { get; init; } = [];
    public bool WasQuarantined { get; init; }
    public int ThreatCount { get; init; }
    public string Severity { get; init; } = "Nie podano przez Defendera";
    public string DefenderAction { get; init; } = "Nie podano w komunikacie Defendera";
    public string Reason { get; init; } = "Nie podano w komunikacie Defendera";
    public DateTimeOffset ScannedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class RelayShieldThreatException : InvalidOperationException
{
    public RelayShieldThreatException(string message, RelayShieldScanResult scan, string modName)
        : base(message)
    {
        Scan = scan;
        ModName = modName;
    }

    public RelayShieldScanResult Scan { get; }
    public string ModName { get; }
}

public sealed record SafeScanProgress(
    int Percent,
    int Processed,
    int Total,
    string Description);

public sealed record SafeScanResult
{
    public required Guid GameId { get; init; }
    public required int ActiveBeforeScan { get; init; }
    public required int Scanned { get; init; }
    public required int Clean { get; init; }
    public required int Threats { get; init; }
    public required int Errors { get; init; }
    public required IReadOnlyList<Mod> UpdatedMods { get; init; }
    public required IReadOnlyList<string> RestoredModIds { get; init; }
}

