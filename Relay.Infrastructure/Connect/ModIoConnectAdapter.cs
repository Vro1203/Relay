using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Connect;

public sealed class ModIoConnectAdapter(
    ConnectApiClient client,
    IConnectCredentialProvider credentials) : IConnectDownloadAdapter
{
    private const int MaximumFiles = 100;

    public ConnectPlatform Platform => ConnectPlatform.ModIo;

    public async Task<ConnectDownloadResult> DownloadFileAsync(
        ModConnectSource source,
        string fileId,
        string version,
        string destinationPath,
        IProgress<ConnectDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (source.Platform != Platform
            || !IsNumeric(source.PlatformGameId)
            || !IsNumeric(source.PlatformModId)
            || !IsNumeric(fileId))
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InsufficientEvidence,
                "Brak liczbowych game ID, mod ID i file ID mod.io.");
        }

        var gameId = source.PlatformGameId!;
        var modId = source.PlatformModId!;
        var fileUrl =
            $"https://g-{Uri.EscapeDataString(gameId)}.modapi.io/v1/games/{Uri.EscapeDataString(gameId)}/mods/{Uri.EscapeDataString(modId)}/files/{Uri.EscapeDataString(fileId)}";
        var fileResponse = await SendAsync(fileUrl, cancellationToken);
        if (fileResponse.Status != ConnectPlatformOperationStatus.Succeeded)
        {
            return DownloadFailure(fileResponse.Status, fileResponse.Diagnostic, fileResponse.RetryAfter);
        }

        try
        {
            using var document = JsonDocument.Parse(fileResponse.Body!);
            var file = document.RootElement;
            if (TryApiError(file, out var error))
                return DownloadFailure(error.Status, error.Diagnostic, error.RetryAfter);
            if (!string.Equals(ConnectJson.Text(file, "id"), fileId, StringComparison.Ordinal)
                || !string.Equals(ConnectJson.Text(file, "mod_id"), modId, StringComparison.Ordinal)
                || !string.Equals(ConnectJson.Text(file, "game_id"), gameId, StringComparison.Ordinal))
            {
                return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                    "mod.io nie potwierdziło dokładnej gry, moda i pliku.");
            }

            var actualVersion = ReadVersion(file);
            if (string.IsNullOrWhiteSpace(actualVersion)
                || !actualVersion.Equals(version, StringComparison.OrdinalIgnoreCase))
            {
                return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                    "Wersja pliku mod.io nie zgadza się z wersją żądanej aktualizacji.");
            }

            if (!ConnectJson.TryProperty(file, "download", out var download)
                || !Uri.TryCreate(
                    ConnectJson.Text(download, "binary_url"),
                    UriKind.Absolute,
                    out var binaryUri)
                || !IsTrustedModIoDownload(binaryUri, gameId, modId, fileId))
            {
                return DownloadFailure(ConnectPlatformOperationStatus.AccessDenied,
                    "mod.io nie udostępniło świeżego, zweryfikowanego linku pobierania.");
            }

            var fileMetadata = ParseFile(file);
            return await client.DownloadToFileAsync(
                binaryUri,
                Platform,
                credentials,
                destinationPath,
                fileMetadata?.Size,
                fileMetadata?.Md5,
                requiresApiKey: true,
                apiKeyInQuery: true,
                progress: progress,
                cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                "mod.io zwróciło nieprawidłowe metadane pliku.");
        }
    }

    public async Task<ConnectPlatformLookupResult> FindMatchesAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryReadIds(input, out var gameId, out var modId))
        {
            return new ConnectPlatformLookupResult
            {
                Platform = Platform,
                Status = ConnectPlatformOperationStatus.InsufficientEvidence,
                Diagnostic = "Brak liczbowych game ID i mod ID mod.io; nazwy nie są używane jako dopasowanie."
            };
        }

        var modUrl = $"https://g-{Uri.EscapeDataString(gameId)}.modapi.io/v1/games/{Uri.EscapeDataString(gameId)}/mods/{Uri.EscapeDataString(modId)}";
        var modResponse = await SendAsync(modUrl, cancellationToken);
        if (modResponse.Status != ConnectPlatformOperationStatus.Succeeded)
            return ConnectJson.Failure(Platform, modResponse);

        JsonDocument modDocument;
        try
        {
            modDocument = JsonDocument.Parse(modResponse.Body!);
        }
        catch (JsonException)
        {
            return ConnectJson.InvalidResponse(Platform, "mod.io zwróciło nieprawidłowy JSON moda.");
        }

        using (modDocument)
        {
            var mod = modDocument.RootElement;
            if (TryApiError(mod, out var apiError))
                return apiError;
            if (!string.Equals(ConnectJson.Text(mod, "id"), modId, StringComparison.Ordinal)
                || !string.Equals(ConnectJson.Text(mod, "game_id"), gameId, StringComparison.Ordinal))
            {
                return ConnectJson.InvalidResponse(
                    Platform,
                    "mod.io zwróciło moda lub grę niezgodną z żądanymi identyfikatorami.");
            }

            var filesUrl = $"{modUrl}/files?_limit={MaximumFiles}&_sort=-date_added";
            var filesResponse = await SendAsync(filesUrl, cancellationToken);
            if (filesResponse.Status != ConnectPlatformOperationStatus.Succeeded)
                return ConnectJson.Failure(Platform, filesResponse);

            try
            {
                using var filesDocument = JsonDocument.Parse(filesResponse.Body!);
                var filesRoot = filesDocument.RootElement;
                if (TryApiError(filesRoot, out apiError))
                    return apiError;
                var fileElements = ReadFileElements(filesRoot);
                var files = fileElements
                    .Select(ParseFile)
                    .Where(file => file is not null)
                    .Select(file => file!)
                    .ToArray();
                var matchingFileId = input.ExistingSource?.DownloadedFileId;
                var latest = ConnectJson.TryProperty(mod, "modfile", out var latestValue)
                    ? ParseFile(latestValue)
                    : null;
                var allFiles = latest is null
                    ? files
                    : files.Append(latest)
                        .DistinctBy(file => file.Id, StringComparer.Ordinal)
                        .ToArray();
                string? archiveMd5 = null;
                string? archiveHashDiagnostic = null;
                if (!string.IsNullOrWhiteSpace(input.ArchivePath) && File.Exists(input.ArchivePath))
                {
                    try
                    {
                        archiveMd5 = await ConnectArchiveHasher.CalculateMd5Async(
                            input.ArchivePath,
                            cancellationToken);
                    }
                    catch (IOException)
                    {
                        archiveHashDiagnostic = "Nie udało się odczytać archiwum do porównania sumy mod.io.";
                    }
                    catch (UnauthorizedAccessException)
                    {
                        archiveHashDiagnostic = "Brak dostępu do archiwum; nie porównano sumy mod.io.";
                    }
                }

                var matchingHashFiles = archiveMd5 is null
                    ? Array.Empty<ConnectRemoteFile>()
                    : allFiles.Where(file =>
                            !string.IsNullOrWhiteSpace(file.Md5)
                            && string.Equals(file.Md5, archiveMd5, StringComparison.OrdinalIgnoreCase))
                        .DistinctBy(file => file.Id, StringComparer.Ordinal)
                        .ToArray();
                var hashVersions = matchingHashFiles
                    .Where(file => !string.IsNullOrWhiteSpace(file.Version))
                    .Select(file => file.Version!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var remoteChecksumsAvailable = allFiles.Any(file => !string.IsNullOrWhiteSpace(file.Md5));
                var exactFileById = allFiles.FirstOrDefault(file =>
                    !string.IsNullOrWhiteSpace(matchingFileId)
                    && file.Id.Equals(matchingFileId, StringComparison.Ordinal));
                var installedFile = matchingHashFiles.Length == 1
                    ? matchingHashFiles[0]
                    : matchingHashFiles.Length > 1 || (archiveMd5 is not null && remoteChecksumsAvailable)
                        ? null
                        : exactFileById;
                var localVersion = input.Identity?.Version ?? input.ExistingSource?.InstalledVersion;
                if (installedFile is null && matchingHashFiles.Length == 0 && !remoteChecksumsAvailable
                    && !string.IsNullOrWhiteSpace(localVersion))
                {
                    var versionMatches = allFiles.Where(file => string.Equals(
                        file.Version,
                        localVersion,
                        StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (versionMatches.Length == 1)
                        installedFile = versionMatches[0];
                }
                var installedVersion = hashVersions.Length == 1
                    ? hashVersions[0]
                    : installedFile?.Version ?? localVersion;
                var downloadedFileId = matchingHashFiles.Length == 1
                    ? matchingHashFiles[0].Id
                    : matchingHashFiles.Length > 1 || (archiveMd5 is not null && remoteChecksumsAvailable)
                        ? null
                        : installedFile?.Id;
                var exactLink = true;
                var pageUrl = ConnectJson.ValidateApiPage(
                    ConnectJson.Text(mod, "profile_url"),
                    "mod.io")
                    ?? $"https://mod.io/g/{Uri.EscapeDataString(gameId)}/m/{Uri.EscapeDataString(modId)}";
                var source = ConnectJson.CreateSource(
                    input,
                    Platform,
                    gameId,
                    modId,
                    modId,
                    ConnectJson.Text(mod, "name"),
                    ConnectJson.Text(
                        ConnectJson.TryProperty(mod, "submitted_by", out var submitter)
                            ? submitter
                            : default,
                        "username"),
                    installedVersion,
                    pageUrl,
                    downloadedFileId,
                    ConnectJson.Text(mod, "description") ?? ConnectJson.Text(mod, "summary"),
                    ConnectJson.Date(mod, "date_updated") ?? ConnectJson.Date(mod, "date_added"),
                    installedFile?.Changelog ?? latest?.Changelog,
                    allFiles,
                    allFiles.Where(file => !string.IsNullOrWhiteSpace(file.Version))
                        .Select(file => new ConnectRemoteVersion
                        {
                            Version = file.Version!,
                            FileId = file.Id,
                            PublishedAt = file.CreatedAt,
                            Changelog = file.Changelog
                        })
                        .DistinctBy(version => version.FileId, StringComparer.Ordinal)
                        .ToArray(),
                    ConnectJson.ObjectLabels(mod, "dependencies"),
                    exactLink,
                    "ModIoExactGameAndModIds",
                    $"{gameId}/{modId}");
                if (archiveMd5 is not null)
                {
                    var hashConfidence = matchingHashFiles.Length == 1
                        ? ModIdentityConfidence.Confirmed
                        : matchingHashFiles.Length > 1
                            ? ModIdentityConfidence.Inferred
                            : ModIdentityConfidence.Unknown;
                    source = source with
                    {
                        Evidence = source.Evidence
                            .Append(new ConnectSourceEvidence
                            {
                                Kind = matchingHashFiles.Length == 0
                                    ? "ModIoArchiveMd5NoMatch"
                                    : "ModIoOriginalArchiveMd5",
                                Value = archiveMd5,
                                Confidence = hashConfidence
                            })
                            .Concat(matchingHashFiles.Select(file => new ConnectSourceEvidence
                            {
                                Kind = "ModIoFileId",
                                Value = file.Id,
                                Confidence = hashConfidence
                            }))
                            .ToArray()
                    };
                }

                var expectedTotal = ConnectJson.Integer(filesRoot, "result_total");
                var partial = (expectedTotal is not null && expectedTotal > files.Length)
                    || archiveHashDiagnostic is not null;
                return new ConnectPlatformLookupResult
                {
                    Platform = Platform,
                    Status = ConnectPlatformOperationStatus.Succeeded,
                    Sources = [source],
                    FetchedAt = DateTimeOffset.UtcNow,
                    IsPartial = partial,
                    Diagnostic = string.Join(
                        " ",
                        new[]
                        {
                            expectedTotal is not null && expectedTotal > files.Length
                                ? $"Pobrano pierwsze {files.Length} z {expectedTotal} plików mod.io."
                                : null,
                            archiveHashDiagnostic
                        }.Where(message => !string.IsNullOrWhiteSpace(message)))
                };
            }
            catch (JsonException)
            {
                return ConnectJson.InvalidResponse(Platform, "mod.io zwróciło nieprawidłowy JSON listy plików.");
            }
        }
    }

    private async Task<ConnectApiResponse> SendAsync(
        string url,
        CancellationToken cancellationToken) =>
        await client.SendJsonAsync(
            () =>
            {
                var request = ConnectApiClient.CreateJsonRequest(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("X-Modio-Platform", "windows");
                return request;
            },
            Platform,
            credentials,
            requiresApiKey: true,
            apiKeyInQuery: true,
            cancellationToken);

    private static IReadOnlyList<JsonElement> ReadFileElements(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToArray();
        return ConnectJson.Objects(root, "data");
    }

    private static ConnectRemoteFile? ParseFile(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return null;
        var id = ConnectJson.Text(value, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return new ConnectRemoteFile
        {
            Id = id,
            Name = ConnectJson.Text(value, "filename"),
            Version = ReadVersion(value),
            Md5 = ConnectJson.Text(
                ConnectJson.TryProperty(value, "filehash", out var filehash)
                    ? filehash
                    : default,
                "md5"),
            Size = ConnectJson.Integer(value, "filesize"),
            CreatedAt = ConnectJson.Date(value, "date_added"),
            UpdatedAt = ConnectJson.Date(value, "date_updated"),
            Changelog = ConnectJson.Text(value, "changelog"),
            Platforms = ReadPlatforms(value)
        };
    }

    private static IReadOnlyList<ConnectRemotePlatform>? ReadPlatforms(JsonElement value)
    {
        var platforms = ConnectJson.Objects(value, "platforms")
            .Select(platform => new ConnectRemotePlatform
            {
                Platform = ConnectJson.Text(platform, "platform") ?? string.Empty,
                Status = ReadPlatformStatus(platform)
            })
            .Where(platform => platform.Platform.Length > 0)
            .ToArray();
        return platforms.Length == 0 ? null : platforms;
    }

    private static int ReadPlatformStatus(JsonElement platform)
    {
        var status = ConnectJson.Integer(platform, "status");
        return status is >= 0 and <= 3 ? (int)status.Value : -1;
    }

    private static string? ReadVersion(JsonElement value)
    {
        var version = ConnectJson.Text(value, "version");
        if (!string.IsNullOrWhiteSpace(version))
            return version;
        var major = ConnectJson.Integer(value, "version_major");
        var minor = ConnectJson.Integer(value, "version_minor");
        var patch = ConnectJson.Integer(value, "version_patch");
        if (major is not null && minor is not null && patch is not null)
            return $"{major}.{minor}.{patch}";
        return major is null && minor is null && patch is null
            ? ConnectJson.Text(value, "version_label")
            : null;
    }

    private static bool TryApiError(JsonElement root, out ConnectPlatformLookupResult result)
    {
        if (!ConnectJson.TryProperty(root, "error", out var error)
            || error.ValueKind != JsonValueKind.Object)
        {
            result = null!;
            return false;
        }

        var code = ConnectJson.Integer(error, "code");
        var status = code switch
        {
            401 => ConnectPlatformOperationStatus.AuthenticationRequired,
            403 => ConnectPlatformOperationStatus.AccessDenied,
            404 => ConnectPlatformOperationStatus.NotFound,
            429 => ConnectPlatformOperationStatus.RateLimited,
            _ => ConnectPlatformOperationStatus.ConnectionFailed
        };
        result = new ConnectPlatformLookupResult
        {
            Platform = ConnectPlatform.ModIo,
            Status = status,
            Diagnostic = "mod.io zwróciło błąd API; szczegóły odpowiedzi nie zawierają poświadczeń.",
            FetchedAt = DateTimeOffset.UtcNow
        };
        return true;
    }

    private static bool TryReadIds(
        ConnectDetectionInput input,
        out string gameId,
        out string modId)
    {
        gameId = string.Empty;
        modId = string.Empty;
        var source = input.ExistingSource;
        if (source?.Platform == ConnectPlatform.ModIo
            && IsNumeric(source.PlatformGameId)
            && IsNumeric(source.PlatformModId))
        {
            gameId = source.PlatformGameId!;
            modId = source.PlatformModId!;
            return true;
        }

        var value = source?.ModPageUrl ?? input.Identity?.SourceOrigin;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !(uri.Host.Equals("mod.io", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("www.mod.io", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4
            || !segments[0].Equals("g", StringComparison.OrdinalIgnoreCase)
            || !segments[2].Equals("m", StringComparison.OrdinalIgnoreCase)
            || !IsNumeric(segments[1])
            || !IsNumeric(segments[3]))
        {
            return false;
        }
        gameId = segments[1];
        modId = segments[3];
        return true;
    }

    private static bool IsNumeric(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && long.TryParse(value, out _);

    private static bool IsTrustedModIoDownload(
        Uri uri,
        string gameId,
        string modId,
        string fileId)
    {
        if (uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !(uri.Host.Equals("api.mod.io", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals($"g-{gameId}.modapi.io", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 8
            && segments[0].Equals("v1", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("games", StringComparison.OrdinalIgnoreCase)
            && segments[2] == gameId
            && segments[3].Equals("mods", StringComparison.OrdinalIgnoreCase)
            && segments[4] == modId
            && segments[5].Equals("files", StringComparison.OrdinalIgnoreCase)
            && segments[6] == fileId
            && segments[7].Equals("download", StringComparison.OrdinalIgnoreCase);
    }

    private static ConnectDownloadResult DownloadFailure(
        ConnectPlatformOperationStatus status,
        string? diagnostic,
        TimeSpan? retryAfter = null) =>
        new() { Status = status, Diagnostic = diagnostic, RetryAfter = retryAfter };
}
