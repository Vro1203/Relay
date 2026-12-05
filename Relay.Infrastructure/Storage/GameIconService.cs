using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class GameIconService(AppDataPaths paths, IOperationLogger logger, HttpClient? httpClient = null) : IGameIconService
{
    private const int MaximumDownloadedIconBytes = 5 * 1024 * 1024;
    private static readonly HttpClient DefaultHttpClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly SemaphoreSlim BannerDownloadLimit = new(3);

    public async Task<string?> GetSteamBannerAsync(string? appId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!uint.TryParse(appId, out var numericId) || numericId == 0)
        {
            return null;
        }

        var bannerDirectory = Path.Combine(paths.GameIconsDirectory, "Banners");
        var destination = Path.Combine(bannerDirectory,         $"{numericId}_wide.jpg");
        if (File.Exists(destination))
        {
            return destination;
        }

        await BannerDownloadLimit.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(destination))
            {
                return destination;
            }

            var bytes = await DownloadBestBannerAsync(numericId, cancellationToken);
            if (bytes is null)
            {
                await logger.WriteAsync("WARN", $"Grafika Steam {numericId} niedostępna.", cancellationToken);
                return null;
            }

            if (OperatingSystem.IsWindows())
            {
                bytes = await CropBannerAsync(bytes, numericId, cancellationToken);
            }
            Directory.CreateDirectory(bannerDirectory);
            var temporaryPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken);
                File.Move(temporaryPath, destination, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            return destination;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await logger.WriteAsync("WARN", $"Nie udało się pobrać grafiki Steam {numericId}: {exception.Message}", cancellationToken);
            return null;
        }
        finally
        {
            BannerDownloadLimit.Release();
        }
    }

    private async Task<byte[]?> DownloadBestBannerAsync(uint appId, CancellationToken cancellationToken)
    {
        var hero = await DownloadImageAsync(
            $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/library_hero.jpg", cancellationToken);
        if (hero is not null)
        {
            return hero;
        }

        byte[]? best = null;
        var bestScore = double.MinValue;
        foreach (var url in await GetScreenshotUrlsAsync(appId, cancellationToken))
        {
            var candidate = await DownloadImageAsync(url, cancellationToken);
            if (candidate is null)
            {
                continue;
            }

            var score = OperatingSystem.IsWindows()
                ? await TryScoreAsync(candidate, cancellationToken).ConfigureAwait(false)
                : 0;
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return best ?? await DownloadImageAsync(
            $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/header.jpg", cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    private static double TryScore(byte[] bytes)
    {
        try
        {
            return GameBannerCropper.Score(bytes);
        }
        catch (Exception exception) when (exception is ArgumentException or ExternalException or OutOfMemoryException)
        {
            return double.MinValue / 2;
        }
    }

    [SupportedOSPlatform("windows")]
    private static Task<double> TryScoreAsync(byte[] bytes, CancellationToken cancellationToken) =>
        Task.Run(() => TryScore(bytes), cancellationToken);

    private async Task<IReadOnlyList<string>> GetScreenshotUrlsAsync(uint appId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await (httpClient ?? DefaultHttpClient).GetAsync(
                $"https://store.steampowered.com/api/appdetails?appids={appId}&l=english", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty(appId.ToString(), out var app) ||
                !app.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("screenshots", out var screenshots) ||
                screenshots.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return screenshots.EnumerateArray()
                .Take(4)
                .Select(item => item.TryGetProperty("path_full", out var path) ? path.GetString() : null)
                .Where(url => url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                              uri.Scheme == Uri.UriSchemeHttps && uri.Host.EndsWith("steamstatic.com", StringComparison.OrdinalIgnoreCase))
                .Select(url => url!)
                .ToList();
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            await logger.WriteAsync("WARN", $"Nie udało się pobrać zrzutów Steam {appId}: {exception.Message}", cancellationToken);
            return [];
        }
    }

    private async Task<byte[]?> DownloadImageAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await (httpClient ?? DefaultHttpClient).GetAsync(
            url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        if (response.Content.Headers.ContentLength is > MaximumDownloadedIconBytes)
        {
            throw new InvalidDataException("Grafika Steam jest większa niż dozwolony limit.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int count;
        while ((count = await source.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + count > MaximumDownloadedIconBytes)
            {
                throw new InvalidDataException("Grafika Steam jest większa niż dozwolony limit.");
            }

            await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
        }

        var bytes = buffer.ToArray();
        if (!LooksLikeImage(bytes))
        {
            throw new InvalidDataException("Grafika Steam nie jest obrazem PNG ani JPEG.");
        }

        return bytes;
    }

    [SupportedOSPlatform("windows")]
    private async Task<byte[]> CropBannerAsync(byte[] bytes, uint appId, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return bytes;
        }

        try
        {
            return await Task.Run([SupportedOSPlatform("windows")] () => GameBannerCropper.Crop(bytes), cancellationToken);
        }
        catch (Exception exception) when (exception is ArgumentException or ExternalException or OutOfMemoryException)
        {
            await logger.WriteAsync("WARN", $"Nie udało się wykadrować grafiki Steam {appId}: {exception.Message}", cancellationToken);
            return bytes;
        }
    }
    public async Task<string?> SaveBestIconAsync(
        Guid draftId,
        GameDetectionResult detection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(detection);

        if (string.Equals(detection.Platform, "Steam", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(detection.SourceAppId, out var appId))
        {
            return await TryDownloadSteamArtworkAsync(draftId, appId, cancellationToken);
        }

        return null;
    }

    public Task<string> ImportImageAsync(
        Guid draftId,
        string imagePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(imagePath))
        {
            throw new FileNotFoundException("Nie znaleziono wybranego obrazu.", imagePath);
        }

        if (!IsSupportedImage(imagePath))
        {
            throw new InvalidDataException("Wybierz obraz PNG, JPG, JPEG lub ICO.");
        }

        var destination = CreateDestinationPath(draftId);
        return ConvertToPngAsync(imagePath, destination, cancellationToken);
    }

    public async Task DeleteAsync(string? iconPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(iconPath);
        var iconsRoot = Path.GetFullPath(paths.GameIconsDirectory);
        if (!fullPath.StartsWith(
                iconsRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Relay może usuwać wyłącznie własne pliki ikon.");
        }

        if (File.Exists(fullPath))
        {
            await Task.Run(() => File.Delete(fullPath), cancellationToken);
        }
    }

    private async Task<string?> TryDownloadSteamArtworkAsync(
        Guid draftId,
        uint appId,
        CancellationToken cancellationToken)
    {
        var destination = Path.ChangeExtension(CreateDestinationPath(draftId), ".jpg");
        try
        {
            using var response = await (httpClient ?? DefaultHttpClient).GetAsync(
                $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/library_600x900.jpg",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.Content.Headers.ContentLength > MaximumDownloadedIconBytes)
            {
                throw new InvalidDataException("Grafika Steam jest większa niż dozwolony limit.");
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var destinationStream = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (destinationStream.Length + read > MaximumDownloadedIconBytes)
                {
                    throw new InvalidDataException("Grafika Steam jest większa niż dozwolony limit.");
                }

                await destinationStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            var imageBytes = destinationStream.ToArray();
            if (!LooksLikeImage(imageBytes))
            {
                return null;
            }

            await File.WriteAllBytesAsync(destination, imageBytes, cancellationToken);
            return destination;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or InvalidDataException)
        {
            await logger.WriteAsync("WARN", $"Nie udało się pobrać grafiki Steam: {exception.Message}", cancellationToken);
            return null;
        }
    }

    private static async Task<string> ConvertToPngAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (Path.GetExtension(sourcePath).Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                throw new PlatformNotSupportedException("Konwersja ikon ICO jest dostępna w Relay dla Windows.");
            }

            await using var source = new FileStream(
                sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            var header = new byte[8];
            var count = await source.ReadAsync(header, cancellationToken);
            source.Position = 0;
            if (!LooksLikeImage(header.AsSpan(0, count).ToArray()))
            {
                throw new InvalidDataException("Wybrany plik nie zawiera obrazu PNG lub JPEG.");
            }

            await using var destination = new FileStream(
                destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await source.CopyToAsync(destination, cancellationToken);
            return destinationPath;
        }

        return await ConvertWindowsImageToPngAsync(sourcePath, destinationPath, cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    private static Task<string> ConvertWindowsImageToPngAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var image = Image.FromFile(sourcePath);
            image.Save(destinationPath, ImageFormat.Png);
            return destinationPath;
        }, cancellationToken);

    private string CreateDestinationPath(Guid draftId)
    {
        paths.EnsureDirectories();
        return Path.Combine(paths.GameIconsDirectory, $"{draftId:N}-{Guid.NewGuid():N}.png");
    }

    private static bool IsSupportedImage(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".ico";

    private static bool LooksLikeImage(byte[] bytes) =>
        (bytes.Length >= 8 &&
         bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) ||
        (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF);
}
