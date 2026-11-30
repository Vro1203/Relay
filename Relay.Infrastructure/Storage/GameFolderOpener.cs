using System.Diagnostics;
using Relay.Core.Interfaces;

namespace Relay.Infrastructure.Storage;

public sealed class GameFolderOpener : IGameFolderOpener
{
    public Task OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Nie znaleziono folderu gry: {fullPath}");
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Otwieranie folderu w Eksploratorze jest dostępne w Relay dla Windows.");
        }

        var process = Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{fullPath}\"",
            UseShellExecute = true
        });
        if (process is null)
        {
            throw new InvalidOperationException("Nie udało się uruchomić Eksploratora plików.");
        }

        process.Dispose();
        return Task.CompletedTask;
    }
}
