using Relay.Core.Models;

namespace Relay.GameProfiles;

public sealed record GameProfileDescriptor(
    string Id,
    string DisplayName,
    string EngineStatus = "NK",
    string ModDirectoryName = "mods-unpacked",
    bool RequiresGodotModLoader = false,
    GodotModLoaderStatus ModLoaderStatus = GodotModLoaderStatus.BrakPotwierdzenia);
