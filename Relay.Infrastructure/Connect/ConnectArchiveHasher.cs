using System.Security.Cryptography;

namespace Relay.Infrastructure.Connect;

internal static class ConnectArchiveHasher
{
    public static async Task<string> CalculateMd5Async(
        string archivePath,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await MD5.HashDataAsync(stream, cancellationToken))
            .ToLowerInvariant();
    }

    public static async Task<string?> TryCalculateSha256Async(
        string archivePath,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                archivePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken))
                .ToLowerInvariant();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
