using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Connect;

public sealed class NexusModsConnectAdapter(
    ConnectApiClient client,
    IConnectCredentialProvider credentials) : INexusModsConnectAdapter, IConnectDownloadAdapter
{
    private const string Endpoint = "https://api.nexusmods.com/v2/graphql";
    private const int MaximumHashMatches = 5;

    private const string GameQuery = """
        query relayGame($domainName: String) {
          game(domainName: $domainName) {
            id
            name
            domainName
          }
        }
        """;

    private const string ModAndFilesQuery = """
        query relayModAndFiles($modId: ID!, $gameId: ID!) {
          mod(modId: $modId, gameId: $gameId) {
            id
            name
            author
            description
            summary
            version
            updatedAt
            game {
              id
              name
              domainName
            }
          }
          modFiles(modId: $modId, gameId: $gameId) {
            changelogText
            date
            description
            fileId
            category
            categoryId
            groupId
            primary
            name
            modId
            version
          }
        }
        """;

    private const string FileHashQuery = """
        query relayFileHash($md5: String!) {
          fileHash(md5: $md5) {
            createdAt
            fileName
            fileSize
            gameId
            md5
            modFileId
            modFile {
              fileId
              modId
              category
              categoryId
              groupId
              primary
              name
              version
              date
              changelogText
              mod {
                id
                name
                author
                description
                version
                updatedAt
                game {
                  id
                  name
                  domainName
                }
              }
            }
          }
        }
        """;

    private const string FileHashesQuery = """
        query relayFileHashes($md5s: [String!]!) {
          fileHashes(md5s: $md5s) {
            createdAt
            fileName
            fileSize
            gameId
            md5
            modFileId
            modFile {
              fileId
              modId
              category
              categoryId
              groupId
              primary
              name
              version
              date
              changelogText
              mod {
                id
                name
                author
                description
                version
                updatedAt
                game {
                  id
                  name
                  domainName
                }
              }
            }
          }
        }
        """;

    public ConnectPlatform Platform => ConnectPlatform.NexusMods;

    public async Task<ConnectDownloadResult> DownloadFileAsync(
        ModConnectSource source,
        string fileId,
        string version,
        string destinationPath,
        IProgress<ConnectDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (source.Platform != Platform
            || string.IsNullOrWhiteSpace(source.PlatformModId)
            || !long.TryParse(source.PlatformModId, out _))
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InsufficientEvidence,
                "Brak liczbowego Nexus Mod ID.");
        }

        var domain = source.Evidence.FirstOrDefault(evidence =>
            evidence.Kind.Equals("NexusGameDomain", StringComparison.Ordinal))?.Value;
        if (string.IsNullOrWhiteSpace(domain)
            || domain.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InsufficientEvidence,
                "Brak zweryfikowanej domeny gry Nexus dla endpointu pobierania.");
        }

        var remoteFile = source.Files.FirstOrDefault(file =>
            file.Id.Equals(fileId, StringComparison.OrdinalIgnoreCase));
        if (remoteFile?.Version is { Length: > 0 } knownVersion
            && !knownVersion.Equals(version, StringComparison.OrdinalIgnoreCase))
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                "Wersja pliku Nexus nie zgadza się z wersją żądanej aktualizacji.");
        }

        var endpoint =
            $"https://api.nexusmods.com/v1/games/{Uri.EscapeDataString(domain)}/mods/{Uri.EscapeDataString(source.PlatformModId)}/files/{Uri.EscapeDataString(fileId)}/download_link.json";
        var response = await client.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(HttpMethod.Get, endpoint),
            Platform,
            credentials,
            requiresApiKey: true,
            cancellationToken: cancellationToken);
        if (response.Status != ConnectPlatformOperationStatus.Succeeded)
            return DownloadFailure(response.Status, response.Diagnostic, response.RetryAfter);

        Uri? downloadUri;
        try
        {
            using var document = JsonDocument.Parse(response.Body!);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                    "Nexus zwrócił nieprawidłową listę linków pobierania.");
            var link = document.RootElement.EnumerateArray()
                .FirstOrDefault(item => item.ValueKind == JsonValueKind.Object);
            var value = ConnectJson.Text(link, "URI") ?? ConnectJson.Text(link, "uri");
            if (!Uri.TryCreate(value, UriKind.Absolute, out downloadUri))
                return DownloadFailure(ConnectPlatformOperationStatus.AccessDenied,
                    "Nexus nie udostępnił poprawnego bezpośredniego linku pobierania.");
        }
        catch (JsonException)
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                "Nexus zwrócił nieprawidłowy JSON linku pobierania.");
        }

        return await client.DownloadToFileAsync(
            downloadUri,
            Platform,
            credentials,
            destinationPath,
            remoteFile?.Size,
            progress: progress,
            cancellationToken: cancellationToken);
    }

    public async Task<ConnectPlatformLookupResult> FindMatchesAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var knownNexusIds = input.ExistingSource is
        {
            Platform: ConnectPlatform.NexusMods,
            PlatformGameId: not null,
            PlatformModId: not null
        } knownSource
            && long.TryParse(knownSource.PlatformModId, out _);
        string? archiveMd5 = null;

        if (!string.IsNullOrWhiteSpace(input.ArchivePath) && File.Exists(input.ArchivePath))
        {
            string md5;
            try
            {
                md5 = await ConnectArchiveHasher.CalculateMd5Async(
                    input.ArchivePath,
                    cancellationToken);
                archiveMd5 = md5;
            }
            catch (IOException)
            {
                return new ConnectPlatformLookupResult
                {
                    Platform = Platform,
                    Status = ConnectPlatformOperationStatus.InvalidResponse,
                    Diagnostic = "Nie udało się odczytać oryginalnego archiwum do identyfikacji Nexus.",
                    FetchedAt = DateTimeOffset.UtcNow
                };
            }
            catch (UnauthorizedAccessException)
            {
                return new ConnectPlatformLookupResult
                {
                    Platform = Platform,
                    Status = ConnectPlatformOperationStatus.InvalidResponse,
                    Diagnostic = "Brak dostępu do oryginalnego archiwum do identyfikacji Nexus.",
                    FetchedAt = DateTimeOffset.UtcNow
                };
            }

            var hashResult = await FindByMd5Async(input, md5, FileHashQuery, "md5", cancellationToken);
            if (hashResult.Status != ConnectPlatformOperationStatus.Succeeded
                || hashResult.Sources.Count > 0
                || !knownNexusIds)
            {
                return hashResult;
            }
        }

        if (!knownNexusIds)
            return InsufficientEvidence(
                "Brak identyfikatora Nexus i oryginalnego archiwum do obliczenia MD5.");

        var source = input.ExistingSource!;
        var gameId = await ResolveGameIdAsync(source.PlatformGameId!, cancellationToken);
        if (gameId.Response is not null)
            return ConnectJson.Failure(Platform, gameId.Response);
        if (gameId.Id is null)
            return new ConnectPlatformLookupResult
            {
                Platform = Platform,
                Status = ConnectPlatformOperationStatus.NotFound,
                Diagnostic = "Nie znaleziono gry Nexus wskazanej przez identyfikator źródła.",
                FetchedAt = DateTimeOffset.UtcNow
            };
        return await FindByPlatformIdsAsync(
            input,
            gameId.Id,
            source.PlatformModId!,
            confirmed: true,
            cancellationToken: cancellationToken,
            unmatchedArchiveMd5: archiveMd5);
    }

    public async Task<IReadOnlyList<ConnectPlatformLookupResult>> FindMatchesAsync(
        IReadOnlyCollection<ConnectDetectionInput> inputs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
            return [];
        if (inputs.Count > 50)
        {
            return inputs.Select(_ => new ConnectPlatformLookupResult
            {
                Platform = Platform,
                Status = ConnectPlatformOperationStatus.InsufficientEvidence,
                Diagnostic = "Zapytanie Nexus fileHashes jest ograniczone do 50 archiwów."
            }).ToArray();
        }

        var archiveHashes = new List<(int Index, ConnectDetectionInput Input, string Hash)>();
        var results = new ConnectPlatformLookupResult?[inputs.Count];
        var indexedInputs = inputs.Select((input, index) => (input, index)).ToArray();
        foreach (var (input, index) in indexedInputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(input.ExistingSource?.PlatformGameId)
                && !string.IsNullOrWhiteSpace(input.ExistingSource.PlatformModId)
                && input.ExistingSource.Platform == ConnectPlatform.NexusMods)
            {
                results[index] = await FindMatchesAsync(input, cancellationToken);
                continue;
            }
            if (string.IsNullOrWhiteSpace(input.ArchivePath))
            {
                results[index] = InsufficientEvidence(
                    "Brak identyfikatora Nexus i oryginalnego archiwum do obliczenia MD5.");
                continue;
            }
            try
            {
                var hash = await ConnectArchiveHasher.CalculateMd5Async(
                    input.ArchivePath,
                    cancellationToken);
                archiveHashes.Add((index, input, hash));
            }
            catch (IOException)
            {
                results[index] = new ConnectPlatformLookupResult
                {
                    Platform = Platform,
                    Status = ConnectPlatformOperationStatus.InvalidResponse,
                    Diagnostic = "Nie udało się odczytać oryginalnego archiwum do identyfikacji Nexus."
                };
            }
            catch (UnauthorizedAccessException)
            {
                results[index] = new ConnectPlatformLookupResult
                {
                    Platform = Platform,
                    Status = ConnectPlatformOperationStatus.InvalidResponse,
                    Diagnostic = "Brak dostępu do oryginalnego archiwum do identyfikacji Nexus."
                };
            }
        }

        if (archiveHashes.Count == 0)
            return results.Select(result => result!).ToArray();

        var hashes = archiveHashes.Select(pair => pair.Hash)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var response = await SendGraphQlAsync(
            FileHashesQuery,
            new { md5s = hashes },
            cancellationToken);
        if (response.Status != ConnectPlatformOperationStatus.Succeeded)
        {
            foreach (var (index, _, _) in archiveHashes)
                results[index] = ConnectJson.Failure(Platform, response);
            return results.Select(result => result!).ToArray();
        }

        try
        {
            using var document = JsonDocument.Parse(response.Body!);
            if (TryGraphQlError(document.RootElement, out var errorStatus))
            {
                foreach (var (index, _, _) in archiveHashes)
                    results[index] = errorStatus;
                return results.Select(result => result!).ToArray();
            }
            var data = RequiredObject(document.RootElement, "data");
            var matches = ConnectJson.Objects(data, "fileHashes");
            foreach (var (index, input, hash) in archiveHashes)
                results[index] = BuildHashResult(input, hash, matches);
            return results.Select(result => result!).ToArray();
        }
        catch (JsonException)
        {
            foreach (var (index, _, _) in archiveHashes)
                results[index] = ConnectJson.InvalidResponse(
                    Platform,
                    "Odpowiedź Nexus GraphQL nie zawiera prawidłowego JSON.");
            return results.Select(result => result!).ToArray();
        }
    }

    private async Task<ConnectPlatformLookupResult> FindByMd5Async(
        ConnectDetectionInput input,
        string md5,
        string query,
        string variableName,
        CancellationToken cancellationToken)
    {
        var response = await SendGraphQlAsync(
            query,
            new Dictionary<string, object> { [variableName] = md5 },
            cancellationToken);
        if (response.Status != ConnectPlatformOperationStatus.Succeeded)
            return ConnectJson.Failure(Platform, response);

        try
        {
            using var document = JsonDocument.Parse(response.Body!);
            if (TryGraphQlError(document.RootElement, out var errorStatus))
                return errorStatus;
            var data = RequiredObject(document.RootElement, "data");
            var matches = BuildHashResult(input, md5, ConnectJson.Objects(data, "fileHash"));
            return await EnrichHashMatchesAsync(input, matches, cancellationToken);
        }
        catch (JsonException)
        {
            return ConnectJson.InvalidResponse(Platform, "Odpowiedź Nexus GraphQL nie zawiera prawidłowego JSON.");
        }
    }

    private async Task<ConnectPlatformLookupResult> EnrichHashMatchesAsync(
        ConnectDetectionInput input,
        ConnectPlatformLookupResult hashResult,
        CancellationToken cancellationToken)
    {
        var candidates = hashResult.Sources.Take(MaximumHashMatches).ToArray();
        var enriched = new List<ModConnectSource>(candidates.Length);
        var metadataByMod = new Dictionary<(string GameId, string ModId), ModConnectSource>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(candidate.PlatformGameId)
                || string.IsNullOrWhiteSpace(candidate.PlatformModId))
            {
                continue;
            }

            var key = (candidate.PlatformGameId, candidate.PlatformModId);
            if (!metadataByMod.TryGetValue(key, out var details))
            {
                var detailsResult = await FindByPlatformIdsAsync(
                    input,
                    candidate.PlatformGameId,
                    candidate.PlatformModId,
                    candidate.Status == ConnectSourceStatus.Confirmed,
                    cancellationToken);
                if (detailsResult.Status != ConnectPlatformOperationStatus.Succeeded)
                {
                    return detailsResult with
                    {
                        Sources = enriched.Append(candidate).ToArray(),
                        IsPartial = true,
                        Diagnostic = $"{detailsResult.Diagnostic} Zidentyfikowany plik MD5 zachowano jako częściowy wynik."
                    };
                }

                details = detailsResult.Sources.SingleOrDefault();
                if (details is null)
                    continue;
                metadataByMod.Add(key, details);
            }

            var matchedFileIds = candidate.Files
                .Select(file => file.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matchedFile = details.Files.FirstOrDefault(file =>
                matchedFileIds.Contains(file.Id));
            var files = details.Files.Select(file =>
                matchedFileIds.Contains(file.Id)
                    ? file with { Md5 = candidate.Files.FirstOrDefault(match =>
                        string.Equals(match.Id, file.Id, StringComparison.OrdinalIgnoreCase))?.Md5 }
                    : file).ToArray();
            enriched.Add(details with
            {
                DownloadedFileId = candidate.DownloadedFileId,
                InstalledVersion = candidate.DownloadedFileId is not null
                    ? matchedFile?.Version ?? candidate.InstalledVersion
                    : candidate.InstalledVersion,
                Status = candidate.Status,
                Evidence = candidate.Evidence.Concat(details.Evidence).Distinct().ToArray(),
                Files = files,
                AvailableVersions = details.AvailableVersions.Select(version =>
                {
                    var matchedHashFile = candidate.Files.FirstOrDefault(file =>
                        string.Equals(file.Id, version.FileId, StringComparison.OrdinalIgnoreCase));
                    return matchedHashFile is null
                        ? version
                        : version with { Changelog = matchedHashFile.Changelog ?? version.Changelog };
                }).ToArray()
            });
        }

        var truncated = hashResult.Sources.Count > candidates.Length;
        return hashResult with
        {
            Sources = enriched,
            IsPartial = truncated,
            Diagnostic = truncated
                ? $"Nexus zwrócił więcej niż {MaximumHashMatches} kandydatów; pozostałe nie zostały odpytane."
                : hashResult.Diagnostic
        };
    }

    private ConnectPlatformLookupResult BuildHashResult(
        ConnectDetectionInput input,
        string md5,
        IReadOnlyList<JsonElement> hashes)
    {
        var candidates = new List<ModConnectSource>();
        foreach (var hash in hashes)
        {
            if (!string.Equals(ConnectJson.Text(hash, "md5"), md5, StringComparison.OrdinalIgnoreCase)
                || !ConnectJson.TryProperty(hash, "modFile", out var file)
                || file.ValueKind != JsonValueKind.Object
                || !ConnectJson.TryProperty(file, "mod", out var mod)
                || mod.ValueKind != JsonValueKind.Object
                || !ConnectJson.TryProperty(mod, "game", out var game)
                || game.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var gameId = ConnectJson.Text(hash, "gameId");
            var modId = ConnectJson.Text(file, "modId") ?? ConnectJson.Text(mod, "id");
            if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(modId))
                continue;
            var fileId = ConnectJson.Text(hash, "modFileId")
                ?? ConnectJson.Text(file, "fileId");
            var fileVersion = ConnectJson.Text(file, "version");
            var gameName = ConnectJson.Text(game, "name");
            var gameDomain = ConnectJson.Text(game, "domainName");
            var remoteFile = new ConnectRemoteFile
            {
                Id = fileId ?? string.Empty,
                Name = ConnectJson.Text(hash, "fileName") ?? ConnectJson.Text(file, "name"),
                Version = fileVersion,
                Md5 = md5,
                Size = ConnectJson.Integer(hash, "fileSize"),
                CreatedAt = ConnectJson.Date(hash, "createdAt") ?? ConnectJson.UnixDate(file, "date"),
                Changelog = ConnectJson.TextOrArray(file, "changelogText"),
                Category = ConnectJson.Text(file, "category"),
                CategoryId = ConnectJson.Text(file, "categoryId"),
                GroupId = ConnectJson.Text(file, "groupId"),
                IsPrimary = ConnectJson.Boolean(file, "primary")
            };
            var pageUrl = NexusPageUrl(
                ConnectJson.Text(game, "domainName"),
                modId);
            var candidate = ConnectJson.CreateSource(
                input,
                Platform,
                gameId,
                modId,
                modId,
                ConnectJson.Text(mod, "name"),
                ConnectJson.Text(mod, "author"),
                fileVersion ?? input.Identity?.Version ?? input.ExistingSource?.InstalledVersion,
                pageUrl,
                fileId,
                ConnectJson.Text(mod, "description"),
                ConnectJson.Date(mod, "updatedAt"),
                ConnectJson.TextOrArray(file, "changelogText"),
                [remoteFile],
                fileVersion is null
                    ? []
                    : [new ConnectRemoteVersion
                    {
                        Version = fileVersion,
                        FileId = fileId,
                        PublishedAt = remoteFile.CreatedAt,
                        Changelog = remoteFile.Changelog
                    }],
                [],
                false,
                "NexusOriginalArchiveMd5",
                md5);
            candidates.Add(candidate with
            {
                SupportedGameNames = string.IsNullOrWhiteSpace(gameName) ? [] : [gameName],
                HasCompleteGameEvidence = !string.IsNullOrWhiteSpace(gameName),
                Evidence = candidate.Evidence.Concat(
                [
                    new ConnectSourceEvidence
                    {
                        Kind = "NexusGameId",
                        Value = gameId,
                        Confidence = ModIdentityConfidence.Confirmed
                    },
                    new ConnectSourceEvidence
                    {
                        Kind = "NexusGameDomain",
                        Value = gameDomain ?? string.Empty,
                        Confidence = ModIdentityConfidence.Confirmed
                    },
                    new ConnectSourceEvidence
                    {
                        Kind = "NexusGameName",
                        Value = gameName ?? string.Empty,
                        Confidence = ModIdentityConfidence.Inferred
                    },
                    new ConnectSourceEvidence
                    {
                        Kind = "NexusModId",
                        Value = modId,
                        Confidence = ModIdentityConfidence.Confirmed
                    },
                    new ConnectSourceEvidence
                    {
                        Kind = "NexusFileId",
                        Value = fileId ?? string.Empty,
                        Confidence = ModIdentityConfidence.Confirmed
                    },
                    new ConnectSourceEvidence
                    {
                        Kind = "NexusFileVersion",
                        Value = fileVersion ?? string.Empty,
                        Confidence = string.IsNullOrWhiteSpace(fileVersion)
                            ? ModIdentityConfidence.Unknown
                            : ModIdentityConfidence.Confirmed
                    }
                ]).ToArray()
            });
        }

        if (candidates.Count == 0)
        {
            return new ConnectPlatformLookupResult
            {
                Platform = Platform,
                Status = ConnectPlatformOperationStatus.Succeeded,
                Diagnostic = "Nexus nie znalazł pliku o tym MD5.",
                FetchedAt = DateTimeOffset.UtcNow
            };
        }

        var sources = candidates
            .GroupBy(source => (source.PlatformGameId, source.PlatformModId))
            .Select(group =>
            {
                var first = group.First();
                var files = group.SelectMany(source => source.Files)
                    .Where(file => !string.IsNullOrWhiteSpace(file.Id))
                    .DistinctBy(file => file.Id, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var versions = files.Where(file => !string.IsNullOrWhiteSpace(file.Version))
                    .Select(file => file.Version!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return first with
                {
                    DownloadedFileId = files.Length == 1 ? files[0].Id : null,
                    InstalledVersion = versions.Length == 1
                        ? versions[0]
                        : input.Identity?.Version ?? input.ExistingSource?.InstalledVersion,
                    Files = files,
                    AvailableVersions = files.Where(file => !string.IsNullOrWhiteSpace(file.Version))
                        .Select(file => new ConnectRemoteVersion
                        {
                            Version = file.Version!,
                            FileId = file.Id,
                            PublishedAt = file.CreatedAt,
                            Changelog = file.Changelog
                        })
                        .DistinctBy(version => version.FileId, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                };
            })
            .ToArray();
        var selectedGameSources = sources
            .Where(source => IsSelectedGame(input, source))
            .ToArray();
        var gameMatches = selectedGameSources.Where(source =>
                !string.IsNullOrWhiteSpace(source.DownloadedFileId)
                && source.Evidence.Any(evidence =>
                    evidence.Kind == "NexusFileVersion"
                    && evidence.Confidence == ModIdentityConfidence.Confirmed
                    && !string.IsNullOrWhiteSpace(evidence.Value)))
            .ToArray();
        if (selectedGameSources.Length == 1 && gameMatches.Length == 1)
        {
            var match = gameMatches[0];
            sources = sources.Select(source =>
                source.PlatformGameId == match.PlatformGameId
                && source.PlatformModId == match.PlatformModId
                    ? source with
                    {
                        Status = ConnectSourceStatus.Confirmed,
                        Evidence = source.Evidence.Select(evidence =>
                            evidence.Kind == "NexusOriginalArchiveMd5"
                                ? evidence with { Confidence = ModIdentityConfidence.Confirmed }
                                : evidence).ToArray()
                    }
                    : source).ToArray();
        }

        return new ConnectPlatformLookupResult
        {
            Platform = Platform,
            Status = ConnectPlatformOperationStatus.Succeeded,
            Sources = sources,
            FetchedAt = DateTimeOffset.UtcNow
        };
    }

    private async Task<ConnectPlatformLookupResult> FindByPlatformIdsAsync(
        ConnectDetectionInput input,
        string gameId,
        string modId,
        bool confirmed,
        CancellationToken cancellationToken,
        string? unmatchedArchiveMd5 = null)
    {
        var response = await SendGraphQlAsync(
            ModAndFilesQuery,
            new { gameId, modId },
            cancellationToken);
        if (response.Status != ConnectPlatformOperationStatus.Succeeded)
            return ConnectJson.Failure(Platform, response);

        try
        {
            using var document = JsonDocument.Parse(response.Body!);
            if (TryGraphQlError(document.RootElement, out var errorStatus))
                return errorStatus;
            var data = RequiredObject(document.RootElement, "data");
            if (!ConnectJson.TryProperty(data, "mod", out var mod)
                || mod.ValueKind != JsonValueKind.Object)
            {
                return new ConnectPlatformLookupResult
                {
                    Platform = Platform,
                    Status = ConnectPlatformOperationStatus.NotFound,
                    Diagnostic = "Nie znaleziono moda Nexus o podanych identyfikatorach.",
                    FetchedAt = DateTimeOffset.UtcNow
                };
            }

            var actualModId = ConnectJson.Text(mod, "id");
            var game = ConnectJson.TryProperty(mod, "game", out var gameValue)
                ? gameValue
                : default;
            var actualGameId = ConnectJson.Text(game, "id");
            if (string.IsNullOrWhiteSpace(actualModId)
                || string.IsNullOrWhiteSpace(actualGameId)
                || !string.Equals(actualModId, modId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(actualGameId, gameId, StringComparison.OrdinalIgnoreCase))
            {
                return ConnectJson.InvalidResponse(
                    Platform,
                    "Nexus zwrócił moda lub grę niezgodną z żądanymi identyfikatorami.");
            }

            var files = ParseModFiles(data);
            var knownFileId = unmatchedArchiveMd5 is null
                ? input.ExistingSource?.DownloadedFileId
                : null;
            var installedFile = files.FirstOrDefault(file =>
                !string.IsNullOrWhiteSpace(knownFileId)
                && string.Equals(file.Id, knownFileId, StringComparison.OrdinalIgnoreCase));
            var localVersion = input.Identity?.Version ?? input.ExistingSource?.InstalledVersion;
            var matchingVersionFiles = unmatchedArchiveMd5 is not null || string.IsNullOrWhiteSpace(localVersion)
                ? Array.Empty<ConnectRemoteFile>()
                : files.Where(file => string.Equals(
                    file.Version,
                    localVersion,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
            if (installedFile is null && matchingVersionFiles.Length == 1)
                installedFile = matchingVersionFiles[0];
            var downloadedFileId = installedFile?.Id;
            var installedVersion = installedFile?.Version
                ?? (matchingVersionFiles.Length > 0 ? localVersion : input.Identity?.Version);
            var source = ConnectJson.CreateSource(
                input,
                Platform,
                actualGameId,
                actualModId,
                actualModId,
                ConnectJson.Text(mod, "name"),
                ConnectJson.Text(mod, "author"),
                installedVersion,
                NexusPageUrl(ConnectJson.Text(game, "domainName"), actualModId),
                downloadedFileId,
                ConnectJson.Text(mod, "description") ?? ConnectJson.Text(mod, "summary"),
                ConnectJson.Date(mod, "updatedAt"),
                installedFile?.Changelog ?? files.FirstOrDefault()?.Changelog,
                files,
                files.Where(file => !string.IsNullOrWhiteSpace(file.Version))
                    .Select(file => new ConnectRemoteVersion
                    {
                        Version = file.Version!,
                        FileId = file.Id,
                        PublishedAt = file.CreatedAt,
                        Changelog = file.Changelog
                    })
                    .DistinctBy(version => version.Version, StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                [],
                false,
                "NexusPlatformIdentifiers",
                $"{actualGameId}/{actualModId}");
            var gameName = ConnectJson.Text(game, "name");
            source = source with
            {
                SupportedGameNames = string.IsNullOrWhiteSpace(gameName) ? [] : [gameName],
                HasCompleteGameEvidence = confirmed && !string.IsNullOrWhiteSpace(gameName),
                Evidence = source.Evidence.Append(new ConnectSourceEvidence
                {
                    Kind = "NexusGameName",
                    Value = gameName ?? string.Empty,
                    Confidence = ModIdentityConfidence.Inferred
                }).ToArray()
            };
            if (confirmed && IsSelectedGame(input, source))
            {
                source = source with
                {
                    Status = ConnectSourceStatus.Confirmed,
                    Evidence = source.Evidence.Select(evidence =>
                        evidence.Kind == "NexusPlatformIdentifiers"
                            ? evidence with { Confidence = ModIdentityConfidence.Confirmed }
                            : evidence).ToArray()
                };
            }
            if (unmatchedArchiveMd5 is not null)
            {
                source = source with
                {
                    Evidence = source.Evidence.Append(new ConnectSourceEvidence
                    {
                        Kind = "NexusOriginalArchiveMd5NoMatch",
                        Value = unmatchedArchiveMd5,
                        Confidence = ModIdentityConfidence.Unknown
                    }).ToArray(),
                    InstalledVersion = input.Identity?.Version
                        ?? input.ExistingSource?.InstalledVersion,
                    DownloadedFileId = null
                };
            }
            return new ConnectPlatformLookupResult
            {
                Platform = Platform,
                Status = ConnectPlatformOperationStatus.Succeeded,
                Sources = [source],
                FetchedAt = DateTimeOffset.UtcNow
            };
        }
        catch (JsonException)
        {
            return ConnectJson.InvalidResponse(Platform, "Odpowiedź Nexus GraphQL nie zawiera prawidłowego JSON.");
        }
    }

    private async Task<(string? Id, ConnectApiResponse? Response)> ResolveGameIdAsync(
        string gameIdOrDomain,
        CancellationToken cancellationToken)
    {
        if (long.TryParse(gameIdOrDomain, out _))
            return (gameIdOrDomain, null);
        var response = await SendGraphQlAsync(
            GameQuery,
            new { domainName = gameIdOrDomain },
            cancellationToken);
        if (response.Status != ConnectPlatformOperationStatus.Succeeded)
            return (null, response);
        try
        {
            using var document = JsonDocument.Parse(response.Body!);
            if (TryGraphQlError(document.RootElement, out var errorStatus))
                return (null, new ConnectApiResponse(errorStatus.Status, Diagnostic: errorStatus.Diagnostic));
            var data = RequiredObject(document.RootElement, "data");
            return ConnectJson.TryProperty(data, "game", out var game)
                && game.ValueKind == JsonValueKind.Object
                    ? (ConnectJson.Text(game, "id"), null)
                    : (null, null);
        }
        catch (JsonException)
        {
            return (null, new ConnectApiResponse(
                ConnectPlatformOperationStatus.InvalidResponse,
                Diagnostic: "Nexus zwrócił nieprawidłowy JSON dla gry."));
        }
    }

    private async Task<ConnectApiResponse> SendGraphQlAsync(
        string query,
        object variables,
        CancellationToken cancellationToken) =>
        await client.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(
                HttpMethod.Post,
                Endpoint,
                new { query, variables }),
            Platform,
            credentials,
            cancellationToken: cancellationToken);

    private static IReadOnlyList<ConnectRemoteFile> ParseModFiles(JsonElement data)
    {
        if (!ConnectJson.TryProperty(data, "modFiles", out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item =>
            {
                var id = ConnectJson.Text(item, "fileId");
                return string.IsNullOrWhiteSpace(id)
                    ? null
                    : new ConnectRemoteFile
                    {
                        Id = id,
                        Name = ConnectJson.Text(item, "name"),
                        Version = ConnectJson.Text(item, "version"),
                        CreatedAt = ConnectJson.UnixDate(item, "date"),
                        Changelog = ConnectJson.TextOrArray(item, "changelogText")
                            ?? ConnectJson.Text(item, "description"),
                        Category = ConnectJson.Text(item, "category"),
                        CategoryId = ConnectJson.Text(item, "categoryId"),
                        GroupId = ConnectJson.Text(item, "groupId"),
                        IsPrimary = ConnectJson.Boolean(item, "primary")
                    };
            })
            .Where(file => file is not null)
            .Select(file => file!)
            .ToArray();
    }

    private static bool TryGraphQlError(
        JsonElement root,
        out ConnectPlatformLookupResult errorResult)
    {
        if (!ConnectJson.TryProperty(root, "errors", out var errors)
            || errors.ValueKind != JsonValueKind.Array
            || errors.GetArrayLength() == 0)
        {
            errorResult = null!;
            return false;
        }

        var errorsText = errors.GetRawText();
        var status = errorsText.Contains("UNAUTHENTICATED", StringComparison.OrdinalIgnoreCase)
            || errorsText.Contains("unauth", StringComparison.OrdinalIgnoreCase)
                ? ConnectPlatformOperationStatus.AuthenticationRequired
                : errorsText.Contains("FORBIDDEN", StringComparison.OrdinalIgnoreCase)
                  || errorsText.Contains("forbidden", StringComparison.OrdinalIgnoreCase)
                    ? ConnectPlatformOperationStatus.AccessDenied
                    : errorsText.Contains("NOT_FOUND", StringComparison.OrdinalIgnoreCase)
                      || errorsText.Contains("not found", StringComparison.OrdinalIgnoreCase)
                        ? ConnectPlatformOperationStatus.NotFound
                    : ConnectPlatformOperationStatus.InvalidResponse;
        errorResult = new ConnectPlatformLookupResult
        {
            Platform = ConnectPlatform.NexusMods,
            Status = status,
            Diagnostic = status switch
            {
                ConnectPlatformOperationStatus.InvalidResponse => "Nexus GraphQL odrzucił zapytanie.",
                ConnectPlatformOperationStatus.NotFound => "Nexus nie znalazł wskazanego moda lub pliku.",
                _ => "Nexus GraphQL wymaga poświadczeń lub uprawnień."
            },
            FetchedAt = DateTimeOffset.UtcNow
        };
        return true;
    }

    private static JsonElement RequiredObject(JsonElement parent, string name) =>
        ConnectJson.TryProperty(parent, name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : throw new JsonException($"Brak obiektu '{name}' w odpowiedzi Nexus.");

    private static string? NexusPageUrl(string? domain, string modId) =>
        string.IsNullOrWhiteSpace(domain)
            ? null
            : $"https://www.nexusmods.com/{Uri.EscapeDataString(domain)}/mods/{Uri.EscapeDataString(modId)}";

    private static ConnectDownloadResult DownloadFailure(
        ConnectPlatformOperationStatus status,
        string? diagnostic,
        TimeSpan? retryAfter = null) =>
        new() { Status = status, Diagnostic = diagnostic, RetryAfter = retryAfter };

    private static bool IsSelectedGame(ConnectDetectionInput input, ModConnectSource source)
    {
        var knownGameId = input.ExistingSource?.Platform == ConnectPlatform.NexusMods
            && input.ExistingSource.Status == ConnectSourceStatus.Confirmed
            && input.ExistingSource.LastVerifiedAt is not null
            ? input.ExistingSource.PlatformGameId
            : null;
        if (!string.IsNullOrWhiteSpace(knownGameId))
        {
            return string.Equals(source.PlatformGameId, knownGameId, StringComparison.OrdinalIgnoreCase)
               || source.Evidence.Any(evidence =>
                   evidence.Kind == "NexusGameDomain"
                   && string.Equals(evidence.Value, knownGameId, StringComparison.OrdinalIgnoreCase));
        }

        return source.Evidence.Any(evidence =>
            evidence.Kind == "NexusGameName"
            && string.Equals(
               evidence.Value.Trim(),
               input.GameName.Trim(),
               StringComparison.OrdinalIgnoreCase));
    }

    private static ConnectPlatformLookupResult InsufficientEvidence(string diagnostic) =>
        new()
        {
            Platform = ConnectPlatform.NexusMods,
            Status = ConnectPlatformOperationStatus.InsufficientEvidence,
            Diagnostic = diagnostic
        };
}
