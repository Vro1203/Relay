using Relay.Core.Interfaces;

namespace Relay.Infrastructure.Storage;

internal static class TemporaryPathCleanup
{
    public static async Task DeleteFileAsync(
        string path,
        string operation,
        IOperationLogger? logger)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException exception)
        {
            await ReportFailureAsync(path, operation, exception, logger);
        }
        catch (UnauthorizedAccessException exception)
        {
            await ReportFailureAsync(path, operation, exception, logger);
        }
    }

    public static async Task DeleteDirectoryAsync(
        string path,
        string operation,
        IOperationLogger? logger)
    {
        try
        {
            await Task.Run(
                () => Directory.Delete(path, recursive: true),
                CancellationToken.None);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (IOException exception)
        {
            await ReportFailureAsync(path, operation, exception, logger);
        }
        catch (UnauthorizedAccessException exception)
        {
            await ReportFailureAsync(path, operation, exception, logger);
        }
    }

    private static async Task ReportFailureAsync(
        string path,
        string operation,
        Exception exception,
        IOperationLogger? logger)
    {
        var message = $"Could not remove temporary {operation} '{Path.GetFileName(path)}': {exception.Message}";
        if (logger is null)
            throw new IOException(message, exception);

        await logger.WriteAsync("WARN", message, CancellationToken.None);
    }
}
