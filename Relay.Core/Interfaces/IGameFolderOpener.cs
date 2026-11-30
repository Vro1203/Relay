namespace Relay.Core.Interfaces;

public interface IGameFolderOpener
{
    Task OpenAsync(string path, CancellationToken cancellationToken = default);
}
