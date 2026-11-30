namespace Relay.Core.Models;

public sealed record AppSettings
{
    public string Theme { get; init; } = "Dark";
    public string Language { get; init; } = "pl-PL";
    public bool DynamicPushEnabled { get; init; } = true;
    public bool DynamicHaloEnabled { get; init; } = true;
    public bool SoftShadowEnabled { get; init; } = true;
    public bool AnimationsEnabled { get; init; } = true;
}
