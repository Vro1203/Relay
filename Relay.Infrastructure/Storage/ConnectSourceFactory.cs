using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

internal static class ConnectSourceFactory
{
    public static ModConnectSource FromMod(Mod mod)
    {
        var identity = mod.Identity;
        var sourceUrl = NormalizeUrl(identity?.SourceOrigin);
        var evidence = new List<ConnectSourceEvidence>();
        if (!string.IsNullOrWhiteSpace(identity?.OriginalId))
            evidence.Add(new ConnectSourceEvidence
            {
                Kind = "IdentityId",
                Value = identity.OriginalId,
                Confidence = identity.Confidence
            });
        if (!string.IsNullOrWhiteSpace(identity?.MetadataSource))
            evidence.Add(new ConnectSourceEvidence
            {
                Kind = "IdentityMetadata",
                Value = identity.MetadataSource,
                Confidence = identity.Confidence
            });
        if (sourceUrl is not null)
            evidence.Add(new ConnectSourceEvidence
            {
                Kind = "EmbeddedUrl",
                Value = sourceUrl,
                Confidence = ModIdentityConfidence.Inferred
            });

        var isThunderstoreManifest = IsThunderstoreManifest(identity);
        var urlPlatform = GetPlatform(sourceUrl);
        var platform = urlPlatform;
        if (platform == ConnectPlatform.Unknown && isThunderstoreManifest)
            platform = ConnectPlatform.Thunderstore;
        var platformGameId = (string?)null;
        var platformModId = (string?)null;
        var packageId = (string?)null;
        var recognitionMethod = sourceUrl is null
            ? ConnectRecognitionMethod.Unknown
            : ConnectRecognitionMethod.EmbeddedPlatformUrl;
        var status = ConnectSourceStatus.Unknown;

        if (platform == ConnectPlatform.Thunderstore
            && isThunderstoreManifest
            && !string.IsNullOrWhiteSpace(identity?.OriginalId))
        {
            platformModId = identity.OriginalId;
            packageId = identity.OriginalId;
            status = ConnectSourceStatus.Potential;
            recognitionMethod = ConnectRecognitionMethod.PlatformManifest;
            evidence.Add(new ConnectSourceEvidence
            {
                Kind = "PlatformPackageId",
                Value = identity.OriginalId,
                Confidence = identity.Confidence
            });
        }
        if (sourceUrl is not null
            && urlPlatform != ConnectPlatform.Unknown
            && TryReadPlatformIds(sourceUrl, urlPlatform, out var gameId, out var modId, out var urlPackageId))
        {
            platformGameId = gameId;
            if (platformModId is null)
                platformModId = modId;
            if (packageId is null)
                packageId = urlPackageId;

            status = ConnectSourceStatus.Potential;
        }
        else if (sourceUrl is not null && platform != ConnectPlatform.Unknown
            && status != ConnectSourceStatus.Confirmed)
        {
            status = ConnectSourceStatus.Potential;
        }

        return new ModConnectSource
        {
            ModId = mod.Id,
            GameId = mod.GameId,
            Platform = platform,
            PlatformGameId = platformGameId,
            PlatformModId = platformModId,
            PackageId = packageId,
            Name = identity?.Name ?? mod.Name,
            Author = identity?.Author,
            InstalledVersion = mod.Version ?? identity?.Version,
            ModPageUrl = sourceUrl,
            RecognitionMethod = recognitionMethod,
            Status = status,
            Evidence = evidence
        };
    }

    public static void ValidateManualSource(ModConnectSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Platform == ConnectPlatform.Unknown || source.Status != ConnectSourceStatus.Manual)
            throw new ArgumentException("Ręczne źródło musi wskazywać platformę i mieć stan Manual.", nameof(source));
        if (string.IsNullOrWhiteSpace(source.PlatformModId)
            && string.IsNullOrWhiteSpace(source.PackageId)
            && string.IsNullOrWhiteSpace(source.ModPageUrl))
        {
            throw new ArgumentException("Ręczne źródło musi zawierać identyfikator moda, pakietu lub adres strony.", nameof(source));
        }

        var normalizedUrl = NormalizeUrl(source.ModPageUrl);
        if (!string.IsNullOrWhiteSpace(source.ModPageUrl) && normalizedUrl is null)
            throw new ArgumentException("Adres źródła musi być prawidłowym adresem HTTP lub HTTPS.", nameof(source));
        if (normalizedUrl is not null && GetPlatform(normalizedUrl) != source.Platform)
            throw new ArgumentException("Domena strony nie odpowiada wybranej platformie.", nameof(source));
    }

    public static ModConnectSource NormalizeManualSource(ModConnectSource source)
    {
        ValidateManualSource(source);
        var normalizedUrl = NormalizeUrl(source.ModPageUrl);
        if (normalizedUrl is null
            || !TryReadPlatformIds(normalizedUrl, source.Platform, out var gameId, out var modId, out var packageId))
        {
            return source;
        }
        return source with
        {
            ModPageUrl = normalizedUrl,
            PlatformGameId = source.PlatformGameId ?? gameId,
            PlatformModId = source.PlatformModId ?? modId,
            PackageId = source.PackageId ?? packageId
        };
    }

    private static bool IsThunderstoreManifest(ModIdentity? identity) =>
        identity?.MetadataSource.Equals(
            "manifest.json (Thunderstore)",
            StringComparison.OrdinalIgnoreCase) == true
        && identity.Confidence == ModIdentityConfidence.Confirmed;

    private static ConnectPlatform GetPlatform(string? sourceUrl)
    {
        if (sourceUrl is null || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
            return ConnectPlatform.Unknown;

        var host = uri.Host;
        if (IsHostOrSubdomain(host, "thunderstore.io"))
            return ConnectPlatform.Thunderstore;
        if (IsHostOrSubdomain(host, "nexusmods.com"))
            return ConnectPlatform.NexusMods;
        if (IsHostOrSubdomain(host, "mod.io"))
            return ConnectPlatform.ModIo;
        return ConnectPlatform.Unknown;
    }

    private static bool TryReadPlatformIds(
        string sourceUrl,
        ConnectPlatform platform,
        out string? gameId,
        out string? modId,
        out string? packageId)
    {
        gameId = null;
        modId = null;
        packageId = null;
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
            return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (platform == ConnectPlatform.Thunderstore
            && segments.Length >= 5
            && segments[0].Equals("c", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("p", StringComparison.OrdinalIgnoreCase))
        {
            gameId = segments[1];
            packageId = $"{segments[3]}-{segments[4]}";
            modId = packageId;
            return true;
        }

        if (platform == ConnectPlatform.NexusMods)
        {
            if (segments.Length >= 4
                && segments[0].Equals("games", StringComparison.OrdinalIgnoreCase)
                && segments[2].Equals("mods", StringComparison.OrdinalIgnoreCase)
                && segments[3].All(char.IsDigit))
            {
                gameId = segments[1];
                modId = segments[3];
                return true;
            }

            if (segments.Length >= 3
                && segments[1].Equals("mods", StringComparison.OrdinalIgnoreCase)
                && segments[2].All(char.IsDigit))
            {
                gameId = segments[0];
                modId = segments[2];
                return true;
            }
        }

        if (platform == ConnectPlatform.ModIo
            && segments.Length >= 4
            && segments[0].Equals("g", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("m", StringComparison.OrdinalIgnoreCase))
        {
            gameId = segments[1];
            modId = segments[3];
            return true;
        }

        return false;
    }

    private static string? NormalizeUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    private static bool IsHostOrSubdomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase);
}
