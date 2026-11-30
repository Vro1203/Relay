using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class SteamGameCatalog : IGameCatalog
{
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly TimeSpan SearchCacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ReleaseCacheLifetime = TimeSpan.FromDays(1);
    private readonly HttpClient _client;
    private readonly ConcurrentDictionary<string, SearchCacheEntry> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ReleaseCacheEntry> _releaseCache =
        new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _releaseRequestLimit = new(2, 2);

    public SteamGameCatalog() : this(SharedClient) { }

    public SteamGameCatalog(HttpClient client) => _client = client;

    public async Task<IReadOnlyList<CatalogGame>> SearchAsync(
        string query, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var term = query.Trim();
        if (_cache.TryGetValue(term, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Games;
        }

        _cache.TryRemove(term, out _);
        using var response = await _client.GetAsync(
            $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(term)}&l=english&cc=US",
            cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Katalog Steam zwrócił nieprawidłową odpowiedź.");
        }

        var results = new List<CatalogGame>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("id", out var id) && id.TryGetUInt32(out var appId) &&
                item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(name.GetString()))
            {
                var imageUrl = item.TryGetProperty("tiny_image", out var image) &&
                               image.ValueKind == JsonValueKind.String
                    ? image.GetString()
                    : null;
                results.Add(new CatalogGame(appId.ToString(), name.GetString()!, "Steam")
                {
                    TinyImageUrl = Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri) &&
                                   uri.Scheme == Uri.UriSchemeHttps
                        ? uri.AbsoluteUri
                        : null
                });
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var resultList = results.AsReadOnly();
        _cache[term] = new SearchCacheEntry(resultList, DateTimeOffset.UtcNow + SearchCacheLifetime);
        PruneSearchCache();
        return resultList;
    }

    public async Task<int?> GetReleaseYearAsync(string gameId, CancellationToken cancellationToken = default)
    {
        if (!uint.TryParse(gameId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId))
        {
            return null;
        }

        var key = appId.ToString(CultureInfo.InvariantCulture);
        if (_releaseCache.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Year;
        }

        await _releaseRequestLimit.WaitAsync(cancellationToken);
        try
        {
            if (_releaseCache.TryGetValue(key, out cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return cached.Year;
            }

            using var response = await _client.GetAsync(
                $"https://store.steampowered.com/api/appdetails?appids={key}&filters=release_date&l=english",
                cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty(key, out var game) ||
                !game.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
                !game.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("release_date", out var releaseDate) ||
                !releaseDate.TryGetProperty("date", out var date) || date.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var year = ParseReleaseYear(date.GetString());
            _releaseCache[key] = new ReleaseCacheEntry(year, DateTimeOffset.UtcNow + ReleaseCacheLifetime);
            PruneReleaseCache();
            return year;
        }
        finally
        {
            _releaseRequestLimit.Release();
        }
    }

    private void PruneSearchCache()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _cache)
        {
            if (entry.Value.ExpiresAt <= now)
            {
                _cache.TryRemove(entry.Key, out _);
            }
        }

        while (_cache.Count > 128)
        {
            var oldest = _cache.OrderBy(entry => entry.Value.ExpiresAt).FirstOrDefault();
            if (oldest.Key is null)
            {
                break;
            }

            _cache.TryRemove(oldest.Key, out _);
        }
    }

    private void PruneReleaseCache()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _releaseCache)
        {
            if (entry.Value.ExpiresAt <= now)
            {
                _releaseCache.TryRemove(entry.Key, out _);
            }
        }

        while (_releaseCache.Count > 512)
        {
            var oldest = _releaseCache.OrderBy(entry => entry.Value.ExpiresAt).FirstOrDefault();
            if (oldest.Key is null)
            {
                break;
            }

            _releaseCache.TryRemove(oldest.Key, out _);
        }
    }

    private static int? ParseReleaseYear(string? date)
    {
        if (string.IsNullOrWhiteSpace(date))
        {
            return null;
        }

        var match = Regex.Match(date, @"\b(19|20)\d{2}\b", RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            ? year
            : null;
    }

    private sealed record SearchCacheEntry(IReadOnlyList<CatalogGame> Games, DateTimeOffset ExpiresAt);
    private sealed record ReleaseCacheEntry(int? Year, DateTimeOffset ExpiresAt);
}
