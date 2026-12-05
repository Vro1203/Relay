namespace Relay.Core.Models;

public sealed record BepInExInstallation
{
    public bool IsInstalled { get; init; }
    public string? Version { get; init; }
    public int? MajorVersion { get; init; }
    public string? Runtime { get; init; }
    public string? Architecture { get; init; }
    public bool HasCore { get; init; }
    public bool HasPlugins { get; init; }
    public bool HasPatchers { get; init; }
    public bool HasConfig { get; init; }
    public bool HasWinHttpProxy { get; init; }
    public bool HasDoorstopConfig { get; init; }
}
