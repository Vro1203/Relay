using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Connect;

public sealed class ThunderstoreConnectAdapter(
    ConnectApiClient client,
    IConnectCredentialProvider credentials) : IConnectDownloadAdapter
{
    private const string ApiRoot = "https://thunderstore.io/api/experimental";
    private const int MaximumCommunities = 5;
    private readonly SemaphoreSlim _communityLock = new(1, 1);
    private Dictionary<string, string> _communityNames = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _communitiesReadAt;

    public ConnectPlatform Platform => ConnectPlatform.Thunderstore;

    public async Task<ConnectDownloadResult> DownloadFileAsync(
        ModConnectSource source,
        string fileId,
        string version,
        string destinationPath,
        IProgress<ConnectDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (source.Platform != Platform
            || !TryReadPackageIdentity(source, out var packageNamespace, out var packageName))
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InsufficientEvidence,
                "Brak dokładnego identyfikatora pakietu Thunderstore.");
        }
        if (!fileId.Equals(version, StringComparison.OrdinalIgnoreCase))
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                "Identyfikator wersji Thunderstore nie zgadza się z wersją żądanej aktualizacji.");
        }

        var metadataUrl =
            $"{ApiRoot}/package/{Escape(packageNamespace)}/{Escape(packageName)}/{Escape(version)}/";
        var metadataResponse = await SendAsync(metadataUrl, cancellationToken);
        if (metadataResponse.Status != ConnectPlatformOperationStatus.Succeeded)
        {
            return DownloadFailure(metadataResponse.Status, metadataResponse.Diagnostic, metadataResponse.RetryAfter);
        }

        long? expectedSize;
        string? expectedMd5;
        try
        {
            using var document = JsonDocument.Parse(metadataResponse.Body!);
            var metadata = document.RootElement;
            if (!string.Equals(ConnectJson.Text(metadata, "namespace"), packageNamespace,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(ConnectJson.Text(metadata, "name"), packageName,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(ConnectJson.Text(metadata, "version_number"), version,
                    StringComparison.OrdinalIgnoreCase))
            {
                return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                    "Thunderstore nie potwierdził dokładnego pakietu i numeru wersji.");
            }

            expectedSize = ConnectJson.Integer(metadata, "file_size");
            var fileHash = ConnectJson.TryProperty(metadata, "file_hash", out var hashObject)
                ? hashObject
                : default;
            expectedMd5 = ConnectJson.Text(fileHash, "md5");
        }
        catch (JsonException)
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                "Thunderstore zwrócił nieprawidłowe metadane wersji.");
        }

        var downloadUrl =
            $"https://thunderstore.io/package/download/{Escape(packageNamespace)}/{Escape(packageName)}/{Escape(version)}/";
        return await client.DownloadToFileAsync(
            new Uri(downloadUrl),
            Platform,
            credentials,
            destinationPath,
            expectedSize,
            expectedMd5,
            progress: progress,
            cancellationToken: cancellationToken);
    }

    public async Task<ConnectPlatformLookupResult> FindMatchesAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryReadPackageId(input, out var packageId, out var packageNamespace, out var packageName))
        {
            return new ConnectPlatformLookupResult
            {
                Platform = Platform,
                Status = ConnectPlatformOperationStatus.InsufficientEvidence,
                Diagnostic = "Brak dokładnego identyfikatora Thunderstore namespace/package; nazwy nie są używane jako dopasowanie."
            };
        }

        var expectedCommunity = ReadExpectedCommunity(input);
        var packageResponse = await SendAsync(
            $"{ApiRoot}/package/{Escape(packageNamespace)}/{Escape(packageName)}/",
            cancellationToken);
        if (packageResponse.Status != ConnectPlatformOperationStatus.Succeeded)
            return ConnectJson.Failure(Platform, packageResponse);

        JsonDocument packageDocument;
        try
        {
            packageDocument = JsonDocument.Parse(packageResponse.Body!);
        }
        catch (JsonException)
        {
            return ConnectJson.InvalidResponse(Platform, "Thunderstore zwrócił nieprawidłowy JSON pakietu.");
        }

        using (packageDocument)
        {
            var package = packageDocument.RootElement;
            if (!string.Equals(ConnectJson.Text(package, "namespace"), packageNamespace, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(ConnectJson.Text(package, "name"), packageName, StringComparison.OrdinalIgnoreCase))
            {
                return ConnectJson.InvalidResponse(
                    Platform,
                    "Thunderstore zwrócił pakiet o identyfikatorze innym niż żądany.");
            }

            var archiveManifestCandidate = input.Identity?.MetadataSource.Contains(
                "Thunderstore", StringComparison.OrdinalIgnoreCase) == true
                && string.Equals(input.Identity.OriginalId, packageName, StringComparison.OrdinalIgnoreCase);
            if (archiveManifestCandidate)
            {
                var metadata = ConnectJson.TryProperty(package, "latest", out var latest) ? latest : default;
                if (!string.Equals(ConnectJson.Text(metadata, "version_number"), input.Identity!.Version,
                    StringComparison.OrdinalIgnoreCase))
                {
                    var versionResponse = await SendAsync(
                        $"{ApiRoot}/package/{Escape(packageNamespace)}/{Escape(packageName)}/{Escape(input.Identity.Version ?? string.Empty)}/",
                        cancellationToken);
                    if (versionResponse.Status != ConnectPlatformOperationStatus.Succeeded)
                        return ConnectJson.Failure(Platform, versionResponse);
                    try
                    {
                        using var versionDocument = JsonDocument.Parse(versionResponse.Body!);
                        metadata = versionDocument.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return ConnectJson.InvalidResponse(Platform, "Nieprawidłowe metadane wersji Thunderstore.");
                    }
                }
                if (!MatchesArchiveManifest(input.Identity!, metadata, packageNamespace, packageName))
                    return new ConnectPlatformLookupResult
                    {
                        Platform = Platform,
                        Status = ConnectPlatformOperationStatus.InsufficientEvidence,
                        Diagnostic = "Identyfikator z nazwy archiwum nie został potwierdzony przez dokładną wersję, manifest, adres projektu i deklaracje zależności platformy."
                    };
            }

            var listings = ConnectJson.Objects(package, "community_listings");
            var communities = listings
                .Select(listing => ConnectJson.Text(listing, "community"))
                .Where(community => !string.IsNullOrWhiteSpace(community))
                .Select(community => community!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var allCommunities = communities;

            if (!string.IsNullOrWhiteSpace(expectedCommunity))
            {
                communities = communities
                    .Where(community => community.Equals(expectedCommunity, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (communities.Length == 0)
                {
                    return new ConnectPlatformLookupResult
                    {
                        Platform = Platform,
                        Status = ConnectPlatformOperationStatus.NotFound,
                        Diagnostic = "Ten identyfikator pakietu nie ma wpisu w wskazanej społeczności Thunderstore.",
                        FetchedAt = DateTimeOffset.UtcNow
                    };
                }
            }

            var diagnostics = new List<string>();
            var supportedNames = await ReadCommunityNamesAsync(allCommunities, diagnostics, cancellationToken);
            var gameEvidenceComplete = allCommunities.Length > 0 && allCommunities.All(supportedNames.ContainsKey)
                && _communityNames.Values.Any(name => string.Equals(name.Trim(), input.GameName.Trim(),
                    StringComparison.OrdinalIgnoreCase));
            var selectedCommunities = supportedNames
                .Where(pair => string.Equals(pair.Value.Trim(), input.GameName.Trim(),
                    StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (selectedCommunities.Count > 0 && string.IsNullOrWhiteSpace(expectedCommunity))
                communities = communities.Where(selectedCommunities.Contains).ToArray();
            var isPartial = true;
            communities = communities.Take(MaximumCommunities).ToArray();
            if (communities.Length == 0)
                communities = [string.Empty];

            var sources = new List<ModConnectSource>(communities.Length);
            diagnostics.Add(
                "Udokumentowane API Thunderstore udostępnia najnowszą i wskazaną wersję pakietu, ale nie pełną historię wersji.");
            foreach (var community in communities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (community.Length == 0)
                {
                    diagnostics.Add("Pakiet Thunderstore nie zawiera identyfikatora społeczności.");
                }
                var built = await BuildSourceAsync(
                    input,
                    packageId,
                    packageNamespace,
                    packageName,
                    community,
                    package,
                    diagnostics,
                    cancellationToken);
                var selectedGameMatches = selectedCommunities.Contains(community);
                sources.Add(built with
                {
                    SupportedGameNames = supportedNames.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    HasCompleteGameEvidence = gameEvidenceComplete,
                    Status = gameEvidenceComplete && !selectedGameMatches
                        ? ConnectSourceStatus.Potential
                        : selectedGameMatches && built.PlatformModId == packageId
                            ? ConnectSourceStatus.Confirmed : built.Status,
                    Evidence = archiveManifestCandidate
                        ? built.Evidence.Append(new ConnectSourceEvidence
                        {
                            Kind = "ThunderstoreArchiveManifest",
                            Value = $"{packageId}-{input.Identity!.Version}",
                            Confidence = ModIdentityConfidence.Confirmed
                        }).ToArray() : built.Evidence
                });
            }

            if (isPartial)
            {
                foreach (var source in sources.ToArray())
                {
                    var evidence = source.Evidence.Append(new ConnectSourceEvidence
                    {
                        Kind = "VersionHistoryIncomplete",
                        Value = "Thunderstore did not return the full community version history.",
                        Confidence = ModIdentityConfidence.Unknown
                    }).ToArray();
                    sources[sources.IndexOf(source)] = source with { Evidence = evidence };
                }
            }

            return new ConnectPlatformLookupResult
            {
                Platform = Platform,
                Status = ConnectPlatformOperationStatus.Succeeded,
                Sources = sources,
                FetchedAt = DateTimeOffset.UtcNow,
                IsPartial = isPartial,
                Diagnostic = diagnostics.Count > 0
                    ? string.Join(" ", diagnostics.Distinct(StringComparer.Ordinal))
                    : isPartial
                        ? "Wynik ograniczono do pięciu wpisów społeczności; dostępna jest niepełna lista."
                        : null
            };
        }
    }

    private async Task<Dictionary<string, string>> ReadCommunityNamesAsync(
        IReadOnlyList<string> communities, List<string> diagnostics, CancellationToken cancellationToken)
    {
        await _communityLock.WaitAsync(cancellationToken);
        try
        {
            if (DateTimeOffset.UtcNow - _communitiesReadAt >= TimeSpan.FromMinutes(10))
            {
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string? next = $"{ApiRoot}/community/";
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var page = 0; next is not null && page < 10 && seen.Add(next); page++)
                {
                    var response = await SendAsync(next, cancellationToken);
                    if (response.Status != ConnectPlatformOperationStatus.Succeeded)
                    {
                        diagnostics.Add(response.Diagnostic ?? "Nie udało się odczytać katalogu gier Thunderstore.");
                        break;
                    }
                    try
                    {
                        using var document = JsonDocument.Parse(response.Body!);
                        if (!document.RootElement.TryGetProperty("results", out var items)
                            || items.ValueKind != JsonValueKind.Array)
                            throw new JsonException("Brak listy gier w katalogu Thunderstore.");
                        foreach (var item in ConnectJson.Objects(document.RootElement, "results"))
                        {
                            var id = ConnectJson.Text(item, "identifier");
                            var name = ConnectJson.Text(item, "name");
                            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                                names[id] = name;
                        }
                        var pagination = document.RootElement.TryGetProperty("pagination", out var value)
                            ? value : default;
                        next = ConnectJson.Text(pagination, "next_link");
                        if (next is not null && (!Uri.TryCreate(next, UriKind.Absolute, out var uri)
                            || uri.Scheme != "https" || uri.Host != "thunderstore.io"
                            || uri.Port != 443 || uri.UserInfo.Length != 0
                            || uri.AbsolutePath != "/api/experimental/community/"))
                        {
                            diagnostics.Add("Thunderstore zwrócił nieprawidłowy adres katalogu gier.");
                            break;
                        }
                    }
                    catch (JsonException exception)
                    {
                        diagnostics.Add($"Nieprawidłowy katalog gier Thunderstore: {exception.Message}");
                        break;
                    }
                }
                _communityNames = names;
                _communitiesReadAt = DateTimeOffset.UtcNow;
            }
            if (!communities.All(_communityNames.ContainsKey))
                diagnostics.Add("Nie udało się potwierdzić nazw wszystkich gier pakietu; zgodność gry pozostaje nieznana.");
            return _communityNames.Where(pair => communities.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _communityLock.Release();
        }
    }

    private async Task<ModConnectSource> BuildSourceAsync(
        ConnectDetectionInput input,
        string packageId,
        string packageNamespace,
        string packageName,
        string community,
        JsonElement package,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        var latest = ConnectJson.TryProperty(package, "latest", out var latestValue)
            ? latestValue
            : default;
        var installedVersion = input.Identity?.Version ?? input.ExistingSource?.InstalledVersion;
        var requestedVersion = input.RequiredDependencyVersion ?? installedVersion;
        var latestVersion = ConnectJson.Text(latest, "version_number");
        var versions = string.IsNullOrWhiteSpace(latestVersion)
            ? Array.Empty<ConnectRemoteVersion>()
            :
            new[]
            {
                new ConnectRemoteVersion
                {
                    Version = latestVersion,
                    PublishedAt = ConnectJson.Date(latest, "date_created"),
                    Dependencies = ConnectJson.Strings(latest, "dependencies"),
                    IsActive = ConnectJson.Boolean(latest, "is_active"),
                    IsDeprecated = ConnectJson.Boolean(package, "is_deprecated")
                }
            };

        if (!string.IsNullOrWhiteSpace(requestedVersion)
            && !versions.Any(version => version.Version.Equals(requestedVersion, StringComparison.OrdinalIgnoreCase)))
        {
            var installedResponse = await SendAsync(
                $"{ApiRoot}/package/{Escape(packageNamespace)}/{Escape(packageName)}/{Escape(requestedVersion)}/",
                cancellationToken);
            if (installedResponse.Status == ConnectPlatformOperationStatus.Succeeded
                && TryParseVersion(installedResponse.Body, requestedVersion, out var installed))
            {
                versions = versions.Append(installed).DistinctBy(
                    version => version.Version,
                    StringComparer.OrdinalIgnoreCase).ToArray();
            }
            else
            {
                diagnostics.Add(
                    $"Nie udało się potwierdzić dostępności wersji {requestedVersion} w Thunderstore.");
            }
        }

        var latestChangelog = versions
            .FirstOrDefault(version => version.Version.Equals(latestVersion, StringComparison.OrdinalIgnoreCase))
            ?.Changelog
            ?? ConnectJson.Text(latest, "changelog");
        if (string.IsNullOrWhiteSpace(latestChangelog) && !string.IsNullOrWhiteSpace(latestVersion))
        {
            var changelogResponse = await SendAsync(
                $"{ApiRoot}/package/{Escape(packageNamespace)}/{Escape(packageName)}/{Escape(latestVersion)}/changelog/",
                cancellationToken);
            if (changelogResponse.Status == ConnectPlatformOperationStatus.Succeeded)
            {
                latestChangelog = ParseChangelog(changelogResponse.Body);
                if (string.IsNullOrWhiteSpace(latestChangelog))
                    diagnostics.Add($"Thunderstore zwrócił pusty changelog wersji {latestVersion}.");
            }
            else
            {
                diagnostics.Add(changelogResponse.Diagnostic
                    ?? $"Nie udało się odczytać changelogu wersji {latestVersion} z Thunderstore.");
            }
        }
        if (!string.IsNullOrWhiteSpace(latestChangelog))
        {
            versions = versions.Select(version =>
                version.Version.Equals(latestVersion, StringComparison.OrdinalIgnoreCase)
                    ? version with { Changelog = latestChangelog }
                    : version).ToArray();
        }

        var packageUrl = community.Length > 0
            ? $"https://thunderstore.io/c/{Escape(community)}/p/{Escape(packageNamespace)}/{Escape(packageName)}/"
            : ConnectJson.ValidateApiPage(ConnectJson.Text(package, "package_url"), "thunderstore.io");
        var exactIdentity = string.Equals(
                input.Identity?.OriginalId,
                packageId,
                StringComparison.OrdinalIgnoreCase)
            || string.Equals(input.ExistingSource?.PackageId, packageId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(input.ExistingSource?.PlatformModId, packageId, StringComparison.OrdinalIgnoreCase);
        var gameMatches = !string.IsNullOrWhiteSpace(community)
            && string.Equals(ReadExpectedCommunity(input), community, StringComparison.OrdinalIgnoreCase);
        var confirmed = exactIdentity
            && gameMatches
            && (input.ExistingSource?.Platform is ConnectPlatform.Unknown or ConnectPlatform.Thunderstore);

        var dependencies = ConnectJson.Strings(latest, "dependencies");
        var installedFileId = versions
            .FirstOrDefault(version =>
                version.Version.Equals(requestedVersion, StringComparison.OrdinalIgnoreCase))
            ?.FileId
            ?? input.ExistingSource?.DownloadedFileId;
        return ConnectJson.CreateSource(
            input,
            Platform,
            string.IsNullOrWhiteSpace(community) ? null : community,
            packageId,
            packageId,
            ConnectJson.Text(package, "name"),
            ConnectJson.Text(package, "owner")
                ?? ConnectJson.Text(latest, "team_name"),
            installedVersion,
            packageUrl,
            installedFileId,
            ConnectJson.Text(latest, "description"),
            ConnectJson.Date(package, "date_updated"),
            latestChangelog,
            versions.Select(version => new ConnectRemoteFile
            {
                Id = version.FileId ?? version.Version,
                Name = $"{packageNamespace}-{packageName}-{version.Version}",
                Version = version.Version,
                CreatedAt = version.PublishedAt,
                Changelog = version.Changelog,
                IsActive = version.IsActive,
                IsDeprecated = version.IsDeprecated
            }).ToArray(),
            versions,
            dependencies,
            confirmed,
            "ThunderstoreExactPackageId",
            $"{packageId} ({community})");
    }

    private async Task<ConnectApiResponse> SendAsync(string url, CancellationToken cancellationToken) =>
        await client.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(HttpMethod.Get, url),
            Platform,
            credentials,
            cancellationToken: cancellationToken);

    private static ConnectRemoteVersion? ParseVersion(JsonElement version)
    {
        var number = ConnectJson.Text(version, "version_number");
        return string.IsNullOrWhiteSpace(number)
            ? null
            : new ConnectRemoteVersion
            {
                Version = number,
                FileId = number,
                PublishedAt = ConnectJson.Date(version, "date_created"),
                Dependencies = ConnectJson.Strings(version, "dependencies"),
                IsActive = ConnectJson.Boolean(version, "is_active")
            };
    }

    private static bool TryParseVersion(
        string? body,
        string expectedVersion,
        out ConnectRemoteVersion version)
    {
        try
        {
            using var document = JsonDocument.Parse(body ?? "");
            var parsed = ParseVersion(document.RootElement);
            if (parsed is not null
                && parsed.Version.Equals(expectedVersion, StringComparison.OrdinalIgnoreCase))
            {
                version = parsed;
                return true;
            }
        }
        catch (JsonException)
        {
        }
        version = null!;
        return false;
    }

    private static string? ParseChangelog(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.String
                ? document.RootElement.GetString()
                : ConnectJson.Text(document.RootElement, "markdown")
                    ?? ConnectJson.Text(document.RootElement, "changelog")
                    ?? ConnectJson.Text(document.RootElement, "content");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryReadPackageId(
        ConnectDetectionInput input,
        out string packageId,
        out string packageNamespace,
        out string packageName)
    {
        packageId = string.Empty;
        packageNamespace = string.Empty;
        packageName = string.Empty;
        if (TryReadPackagePath(input.ExistingSource?.ModPageUrl ?? input.Identity?.SourceOrigin,
                out packageNamespace, out packageName))
        {
            packageId = $"{packageNamespace}-{packageName}";
        }
        else
        {
            var candidate = input.ExistingSource?.PackageId
                ?? input.ExistingSource?.PlatformModId
                ?? input.Identity?.OriginalId;
            if (string.IsNullOrWhiteSpace(candidate))
                return false;
            if (!candidate.Contains('-', StringComparison.Ordinal)
                && TryReadArchivePackageId(input, out var archiveId))
                candidate = archiveId;
            var separator = candidate.IndexOf('-');
            if (separator <= 0
                || separator == candidate.Length - 1
                || candidate.LastIndexOf('-') != separator)
            {
                return false;
            }
            packageNamespace = candidate[..separator];
            packageName = candidate[(separator + 1)..];
            packageId = candidate;
        }

        var expectedId = input.Identity?.OriginalId
            ?? input.ExistingSource?.PackageId
            ?? input.ExistingSource?.PlatformModId;
        if (input.Identity?.MetadataSource.Contains("Thunderstore", StringComparison.OrdinalIgnoreCase) == true
            && !string.IsNullOrWhiteSpace(expectedId)
            && !string.Equals(expectedId, packageId, StringComparison.OrdinalIgnoreCase)
            && !(string.Equals(expectedId, packageName, StringComparison.OrdinalIgnoreCase)
                && TryReadArchivePackageId(input, out var archivePackageId)
                && string.Equals(archivePackageId, packageId, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        return packageNamespace.Length > 0 && packageName.Length > 0;
    }

    private static bool TryReadArchivePackageId(ConnectDetectionInput input, out string packageId)
    {
        packageId = string.Empty;
        if (input.Identity is not { } identity
            || !identity.MetadataSource.Contains("Thunderstore", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(identity.OriginalId) || string.IsNullOrWhiteSpace(identity.Version))
            return false;
        var archive = input.ArchiveFileName ?? input.ArchivePath;
        if (string.IsNullOrWhiteSpace(archive))
            return false;
        var stem = Path.GetFileNameWithoutExtension(archive);
        var suffix = $"-{identity.OriginalId}-{identity.Version}";
        if (!stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;
        var owner = stem[..^suffix.Length];
        if (owner.Length == 0 || !owner.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'))
            return false;
        packageId = $"{owner}-{identity.OriginalId}";
        return true;
    }

    private static bool MatchesArchiveManifest(
        ModIdentity identity, JsonElement metadata, string packageNamespace, string packageName)
    {
        var declarations = identity.DependencyAnalysis.Declarations
            .Where(declaration => declaration.Kind == ModDependencyKind.Required
                && declaration.TargetKind == ModDependencyTargetKind.Package
                && declaration.Confidence == ModIdentityConfidence.Confirmed)
            .Select(declaration => declaration.RawDeclaration.Trim())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return identity.DependencyAnalysis.Status.IsConclusive()
            && (!string.IsNullOrWhiteSpace(identity.SourceOrigin) || declarations.Length > 0)
            && string.Equals(ConnectJson.Text(metadata, "namespace"), packageNamespace, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ConnectJson.Text(metadata, "name"), packageName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ConnectJson.Text(metadata, "version_number"), identity.Version, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ConnectJson.Text(metadata, "website_url") ?? string.Empty,
                identity.SourceOrigin ?? string.Empty, StringComparison.Ordinal)
            && declarations.SequenceEqual(ConnectJson.Strings(metadata, "dependencies")
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    private static bool TryReadPackagePath(
        string? value,
        out string packageNamespace,
        out string packageName)
    {
        packageNamespace = string.Empty;
        packageName = string.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !(uri.Host.Equals("thunderstore.io", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".thunderstore.io", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var packageIndex = Array.FindIndex(segments, segment =>
            segment.Equals("p", StringComparison.OrdinalIgnoreCase));
        if (packageIndex >= 0 && segments.Length > packageIndex + 2)
        {
            packageNamespace = Uri.UnescapeDataString(segments[packageIndex + 1]);
            packageName = Uri.UnescapeDataString(segments[packageIndex + 2]);
            return true;
        }
        if (segments.Length >= 3
            && segments[0].Equals("package", StringComparison.OrdinalIgnoreCase))
        {
            packageNamespace = Uri.UnescapeDataString(segments[1]);
            packageName = Uri.UnescapeDataString(segments[2]);
            return true;
        }
        return false;
    }

    private static bool TryReadPackageIdentity(
        ModConnectSource source,
        out string packageNamespace,
        out string packageName)
    {
        if (TryReadPackagePath(source.ModPageUrl, out packageNamespace, out packageName))
            return true;

        packageNamespace = string.Empty;
        packageName = string.Empty;
        var candidate = source.PackageId ?? source.PlatformModId;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;
        var separator = candidate.IndexOf('-');
        if (separator <= 0
            || separator == candidate.Length - 1
            || candidate.LastIndexOf('-') != separator)
        {
            return false;
        }
        packageNamespace = candidate[..separator];
        packageName = candidate[(separator + 1)..];
        return true;
    }

    private static ConnectDownloadResult DownloadFailure(
        ConnectPlatformOperationStatus status,
        string? diagnostic,
        TimeSpan? retryAfter = null) =>
        new() { Status = status, Diagnostic = diagnostic, RetryAfter = retryAfter };

    private static string? ReadExpectedCommunity(ConnectDetectionInput input)
    {
        if (!string.IsNullOrWhiteSpace(input.ExistingSource?.PlatformGameId)
            && input.ExistingSource.Platform == ConnectPlatform.Thunderstore)
        {
            return input.ExistingSource.PlatformGameId;
        }
        if (TryReadPackagePath(input.ExistingSource?.ModPageUrl ?? input.Identity?.SourceOrigin,
                out _, out _)
            && Uri.TryCreate(input.ExistingSource?.ModPageUrl ?? input.Identity?.SourceOrigin, UriKind.Absolute, out var uri))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 5
                && segments[0].Equals("c", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(segments[1]);
            }
        }
        return null;
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
}
