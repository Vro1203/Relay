using System.Globalization;
using System.Text.Json;
using Relay.Core.Interfaces;

namespace Relay.Infrastructure.Storage;

public sealed class SteamGameArtworkService(AppDataPaths paths, IOperationLogger logger, HttpClient? httpClient = null)
    : IGameArtworkService
{
    private const int MaximumImageBytes = 12 * 1024 * 1024;
    private const int MaximumMetadataBytes = 1024 * 1024;
    private static readonly HttpClient DefaultClient = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly SemaphoreSlim _downloadLimit = new(1, 1);
    private HttpClient Client => httpClient ?? DefaultClient;

    public async Task<string?> GetSteamHeroAsync(string? appId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
            return null;

        var directory = Path.Combine(paths.RootDirectory, "GameArtwork");
        var destination = Path.Combine(directory, $"{id}.image");
        if (File.Exists(destination))
            return destination;

        await _downloadLimit.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(destination))
                return destination;

            var hero = new Uri($"https://cdn.akamai.steamstatic.com/steam/apps/{id}/library_hero.jpg");
            var bytes = await TryDownloadImageAsync(hero, id, cancellationToken);
            if (bytes is null)
            {
                var screenshot = await TryGetScreenshotUriAsync(id, cancellationToken);
                if (screenshot is not null)
                    bytes = await TryDownloadImageAsync(screenshot, id, cancellationToken);
            }

            if (bytes is null)
                return null;

            Directory.CreateDirectory(directory);
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            return destination;
        }
        finally
        {
            _downloadLimit.Release();
        }
    }

    private async Task<byte[]?> TryDownloadImageAsync(Uri uri, uint id, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                await logger.WriteAsync("WARN", $"Grafika Steam {id} niedostępna: HTTP {(int)response.StatusCode}.", cancellationToken);
                return null;
            }
            var bytes = await ReadLimitedAsync(response.Content, MaximumImageBytes, cancellationToken);
            if (!LooksLikeImage(bytes))
                throw new InvalidDataException("Grafika Steam nie jest obrazem PNG ani JPEG.");
            return bytes;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or InvalidDataException)
        {
            await logger.WriteAsync("WARN", $"Nie udało się pobrać grafiki Steam {id}: {exception.Message}", cancellationToken);
            return null;
        }
    }

    private async Task<Uri?> TryGetScreenshotUriAsync(uint id, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Client.GetAsync(
                $"https://store.steampowered.com/api/appdetails?appids={id}&filters=screenshots",
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var bytes = await ReadLimitedAsync(response.Content, MaximumMetadataBytes, cancellationToken);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out var game) &&
                game.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True &&
                game.TryGetProperty("data", out var data) &&
                data.TryGetProperty("screenshots", out var screenshots) && screenshots.ValueKind == JsonValueKind.Array)
            {
                foreach (var screenshot in screenshots.EnumerateArray())
                {
                    if (screenshot.TryGetProperty("path_full", out var path) && path.ValueKind == JsonValueKind.String &&
                        Uri.TryCreate(path.GetString(), UriKind.Absolute, out var uri) &&
                        uri.Scheme == Uri.UriSchemeHttps &&
                        (uri.Host.Equals("steamstatic.com", StringComparison.OrdinalIgnoreCase) ||
                         uri.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) ||
                         uri.Host.Equals("steamusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                         uri.Host.EndsWith(".steamusercontent.com", StringComparison.OrdinalIgnoreCase)))
                        return uri;
                }
            }
            await logger.WriteAsync("WARN", $"Steam nie udostępnia zrzutu ekranu dla gry {id}.", cancellationToken);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or JsonException or InvalidOperationException)
        {
            await logger.WriteAsync("WARN", $"Nie udało się pobrać metadanych Steam {id}: {exception.Message}", cancellationToken);
            return null;
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
            throw new InvalidDataException("Odpowiedź Steam przekracza dozwolony rozmiar.");
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
                throw new InvalidDataException("Odpowiedź Steam przekracza dozwolony rozmiar.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        return buffer.ToArray();
    }

    private static bool LooksLikeImage(byte[] bytes) =>
        bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
        bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff });
}
