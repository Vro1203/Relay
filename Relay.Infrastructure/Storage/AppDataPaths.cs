using Relay.Core.Interfaces;

namespace Relay.Infrastructure.Storage;

public sealed class AppDataPaths : IAppDataPaths
{
    public AppDataPaths()
    {
        var testRoot = Environment.GetEnvironmentVariable("RELAY_TEST_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(testRoot))
        {
            RootDirectory = testRoot;
            return;
        }

        RootDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Relay");
    }

    public AppDataPaths(string applicationDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDataRoot);
        RootDirectory = Path.Combine(applicationDataRoot, "Relay");
    }

    public string RootDirectory { get; }
    public string DatabasePath => Path.Combine(RootDirectory, "relay.db");
    public string ShieldDirectory => Path.Combine(RootDirectory, "Shield");
    public string ShieldDatabasePath => Path.Combine(ShieldDirectory, "shield.db");
    public string GameIconsDirectory => Path.Combine(RootDirectory, "GameIcons");
    public string ModsDirectory => Path.Combine(RootDirectory, "Mods");
    public string LoadersDirectory => Path.Combine(RootDirectory, "Loaders");
    public string BackupsDirectory => Path.Combine(RootDirectory, "Backups");
    public string RestoreDirectory => Path.Combine(RootDirectory, "Restore");
    public string SettingsPath => Path.Combine(RootDirectory, "settings.json");
    public string LogPath => Path.Combine(RootDirectory, "logs", "relay.log");

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(ShieldDirectory);
        Directory.CreateDirectory(GameIconsDirectory);
        Directory.CreateDirectory(ModsDirectory);
        Directory.CreateDirectory(LoadersDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(RestoreDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
    }
}
