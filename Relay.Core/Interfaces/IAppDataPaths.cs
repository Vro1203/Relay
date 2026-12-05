namespace Relay.Core.Interfaces;

public interface IAppDataPaths
{
    string RootDirectory { get; }
    string DatabasePath { get; }
    string ShieldDirectory { get; }
    string ShieldDatabasePath { get; }
    string GameIconsDirectory { get; }
    string ModsDirectory { get; }
    string LoadersDirectory { get; }
    string BackupsDirectory { get; }
    string RestoreDirectory { get; }
    void EnsureDirectories();
}
