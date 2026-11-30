using Relay.Core.Models;

namespace Relay.GameProfiles;

public static class GodotGameProfiles
{
    private static readonly IReadOnlyDictionary<string, GameProfileDescriptor> Profiles =
        new Dictionary<string, GameProfileDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            ["godot-3"] = new("godot-3", "Godot 3.x", "GE", "mods-unpacked"),
            ["godot-4"] = new("godot-4", "Godot 4.x", "GE", "mods-unpacked"),
            ["godot-loader"] = new("godot-loader", "Godot Mod Loader", "GE", "mods-unpacked", true),
            ["brotato"] = new("brotato", "Brotato", "GE", "mods-unpacked", true, GodotModLoaderStatus.Wbudowany)
        };

    public static IReadOnlyDictionary<string, GameProfileDescriptor> All => Profiles;

    public static GameProfileDescriptor Resolve(string? profileId, string? engineName)
    {
        if (!string.IsNullOrWhiteSpace(profileId)
            && Profiles.TryGetValue(profileId, out var profile))
            return profile;

        if (!string.IsNullOrWhiteSpace(profileId)
            && profileId.Equals("brotato", StringComparison.OrdinalIgnoreCase))
            return Profiles["brotato"];

        return engineName?.Contains("4.", StringComparison.OrdinalIgnoreCase) == true
            ? Profiles["godot-4"]
            : Profiles["godot-3"];
    }

    public static GameProfileDescriptor Resolve(string? gameName, string? profileId, string? engineName)
    {
        if (gameName?.Contains("Brotato", StringComparison.OrdinalIgnoreCase) == true)
            return Profiles["brotato"];
        return Resolve(profileId, engineName);
    }
}
