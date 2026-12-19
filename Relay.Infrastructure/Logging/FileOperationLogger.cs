using Relay.Core.Interfaces;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Logging;

public sealed class FileOperationLogger(AppDataPaths paths) : IOperationLogger
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task WriteAsync(string level, string message, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(level);
        ArgumentNullException.ThrowIfNull(message);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            paths.EnsureDirectories();
            var safeMessage = DiagnosticTextSanitizer.Sanitize(message);
            var line = $"{DateTimeOffset.UtcNow:O} [{level}] {safeMessage}{Environment.NewLine}";
            await File.AppendAllTextAsync(paths.LogPath, line, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
