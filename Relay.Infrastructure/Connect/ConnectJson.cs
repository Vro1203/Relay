using System.Globalization;
using System.Text.Json;
using Relay.Core.Models;

namespace Relay.Infrastructure.Connect;

internal static class ConnectJson
{
    public static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    public static string? Text(JsonElement element, string name)
    {
        if (!TryProperty(element, name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    public static long? Integer(JsonElement element, string name)
    {
        if (!TryProperty(element, name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        return value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
                ? number
                : null;
    }

    public static bool? Boolean(JsonElement element, string name)
    {
        if (!TryProperty(element, name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out var number) && number is 0 or 1 => number == 1,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    public static DateTimeOffset? Date(JsonElement element, string name)
    {
        var text = Text(element, name);
        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
                ? parsed
                : null;
    }

    public static DateTimeOffset? UnixDate(JsonElement element, string name)
    {
        var value = Integer(element, name);
        if (value is null)
            return null;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(value.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static IReadOnlyList<JsonElement> Objects(JsonElement element, string name)
    {
        if (!TryProperty(element, name, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        return value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToArray();
    }

    public static IReadOnlyList<string> Strings(JsonElement element, string name)
    {
        if (!TryProperty(element, name, out var value))
            return [];
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() is { Length: > 0 } text ? [text] : [];
        if (value.ValueKind != JsonValueKind.Array)
            return [];
        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!)
            .ToArray();
    }

    public static string? TextOrArray(JsonElement element, string name)
    {
        if (!TryProperty(element, name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Array => string.Join(
                Environment.NewLine,
                value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString())
                    .Where(text => !string.IsNullOrWhiteSpace(text))),
            _ => null
        };
    }

    public static IReadOnlyList<string> ObjectLabels(JsonElement element, string name)
    {
        if (!TryProperty(element, name, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        return value.EnumerateArray()
            .Select(item =>
            {
                if (item.ValueKind == JsonValueKind.String)
                    return item.GetString();
                var name = Text(item, "name");
                var packageNamespace = Text(item, "namespace");
                return !string.IsNullOrWhiteSpace(packageNamespace) && !string.IsNullOrWhiteSpace(name)
                    ? $"{packageNamespace}-{name}"
                    : Text(item, "full_name") ?? name;
            })
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static ConnectPlatformLookupResult Failure(
        ConnectPlatform platform,
        ConnectApiResponse response) =>
        new()
        {
            Platform = platform,
            Status = response.Status,
            RetryAfter = response.RetryAfter,
            Diagnostic = response.Diagnostic,
            FetchedAt = DateTimeOffset.UtcNow
        };

    public static ConnectPlatformLookupResult InvalidResponse(
        ConnectPlatform platform,
        string diagnostic) =>
        new()
        {
            Platform = platform,
            Status = ConnectPlatformOperationStatus.InvalidResponse,
            Diagnostic = diagnostic,
            FetchedAt = DateTimeOffset.UtcNow
        };

    public static ModConnectSource CreateSource(
        ConnectDetectionInput input,
        ConnectPlatform platform,
        string? platformGameId,
        string? platformModId,
        string? packageId,
        string? name,
        string? author,
        string? installedVersion,
        string? pageUrl,
        string? downloadedFileId,
        string? description,
        DateTimeOffset? lastUpdatedAt,
        string? latestChangelog,
        IReadOnlyList<ConnectRemoteFile> files,
        IReadOnlyList<ConnectRemoteVersion> versions,
        IReadOnlyList<string> dependencies,
        bool confirmed,
        string evidenceKind,
        string evidenceValue) =>
        new()
        {
            ModId = input.ModId,
            GameId = input.GameId,
            Platform = platform,
            PlatformGameId = platformGameId,
            PlatformModId = platformModId,
            PackageId = packageId,
            Name = name,
            Author = author,
            InstalledVersion = installedVersion,
            ModPageUrl = pageUrl,
            DownloadedFileId = downloadedFileId,
            Description = description,
            LastUpdatedAt = lastUpdatedAt,
            LatestChangelog = latestChangelog,
            Files = files,
            AvailableVersions = versions,
            Dependencies = dependencies,
            RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
            Status = confirmed ? ConnectSourceStatus.Confirmed : ConnectSourceStatus.Potential,
            Evidence =
            [
                new ConnectSourceEvidence
                {
                    Kind = evidenceKind,
                    Value = evidenceValue,
                    Confidence = confirmed
                        ? ModIdentityConfidence.Confirmed
                        : ModIdentityConfidence.Inferred
                }
            ],
            LastVerifiedAt = DateTimeOffset.UtcNow
        };

    public static string? ValidateApiPage(string? value, string domain)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !(uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }
        return uri.AbsoluteUri;
    }
}
