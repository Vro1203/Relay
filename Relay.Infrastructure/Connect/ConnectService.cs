using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Connect;

public sealed class ConnectService(
    IGameRepository games,
    IModRepository mods,
    IModConnectSourceRepository sources,
    IEnumerable<IConnectPlatformAdapter> adapters,
    IDiagnosticsService? diagnostics = null,
    IOperationLogger? logger = null) : IConnectService, IGameMismatchEvidence
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StaleCacheLifetime = TimeSpan.FromHours(24);
    private const int MaximumCacheEntries = 32;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(Guid GameId, Guid ModId), MismatchEntry> _mismatches = new();
    private readonly ConcurrentDictionary<(Guid GameId, Guid ModId), long> _lookupGenerations = new();
    private long _nextLookupGeneration;
    private readonly IConnectPlatformAdapter[] _adapters = adapters
        .OrderBy(adapter => adapter.Platform)
        .ToArray();

    public Task<ModConnectSource?> GetSourceAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default) =>
        sources.GetAsync(gameId, modId, cancellationToken);

    public async Task<IReadOnlyList<ConnectDetectionInput>> GetDetectionInputsAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        var game = (await games.GetAllAsync(cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == gameId);
        if (game is null)
            return [];

        var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
        var knownSources = (await sources.GetSourcesByGameAsync(gameId, cancellationToken))
            .ToDictionary(source => source.ModId);
        return gameMods
            .Where(mod => mod.Identity is null
                || ModIdentityAnalyzer.IsArchiveCurrent(mod.Identity, mod))
            .Select(mod =>
            {
                knownSources.TryGetValue(mod.Id, out var existingSource);
                return new ConnectDetectionInput
                {
                    ModId = mod.Id,
                    GameId = mod.GameId,
                    GameName = game.Name,
                    ModName = mod.Name,
                    ArchivePath = mod.ArchivePath,
                    ArchiveFileName = mod.ArchivePath is null
                        ? null
                        : Path.GetFileName(mod.ArchivePath),
                    Identity = mod.Identity,
                    ExistingSource = existingSource
                };
            })
            .ToArray();
    }

    public async Task<IReadOnlyList<ConnectPlatformLookupResult>> FindMatchesAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var apiMeasurement = ConnectApiClient.BeginRequestMeasurement();
        return await DiagnosticsPerformanceTracker.MeasureAsync(
            diagnostics,
            logger,
            "CONNECT",
            "SourceLookup",
            null,
            () => FindMatchesCoreAsync(input, cancellationToken),
            cancellationToken,
            gameIdOverride: input.GameId,
            gameNameOverride: input.GameName,
            apiRequestCountProvider: () => apiMeasurement.RequestCount);
    }

    private async Task<IReadOnlyList<ConnectPlatformLookupResult>> FindMatchesCoreAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken)
    {
        if (input.ExistingSource?.Status == ConnectSourceStatus.Manual)
            return [];

        var identity = (input.GameId, input.ModId);
        var generation = Interlocked.Increment(ref _nextLookupGeneration);
        _lookupGenerations.AddOrUpdate(identity, generation, (_, previous) => Math.Max(previous, generation));
        var archiveFingerprint = string.IsNullOrWhiteSpace(input.ArchivePath)
            ? null
            : await ConnectArchiveHasher.TryCalculateSha256Async(input.ArchivePath, cancellationToken);
        var cacheable = string.IsNullOrWhiteSpace(input.ArchivePath) || archiveFingerprint is not null;
        var results = new List<ConnectPlatformLookupResult>(_adapters.Length);
        foreach (var adapter in _adapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cacheKey = CacheKey(input, adapter.Platform, archiveFingerprint);
            _cache.TryGetValue(cacheKey, out var cached);
            if (cacheable && cached is not null
                && DateTimeOffset.UtcNow - cached.FetchedAt < CacheLifetime)
            {
                results.Add(cached.Result);
                continue;
            }

            var result = await adapter.FindMatchesAsync(input, cancellationToken);
            if (result.Platform != adapter.Platform)
                throw new InvalidDataException(
                    $"Adapter CONNECT {adapter.GetType().Name} zwrócił wynik dla innej platformy.");
            if (result.Sources.Any(source =>
                    source.Platform != adapter.Platform
                    || source.GameId != input.GameId
                    || source.ModId != input.ModId))
            {
                throw new InvalidDataException(
                    $"Adapter CONNECT {adapter.GetType().Name} zwrócił źródło spoza bieżącej gry, moda lub platformy.");
            }
            if (result.Status == ConnectPlatformOperationStatus.Succeeded)
            {
                result = result with { FetchedAt = result.FetchedAt ?? DateTimeOffset.UtcNow };
                if (cacheable)
                    StoreCacheEntry(cacheKey, result, result.FetchedAt.Value);
            }
            else if (cacheable && cached is not null
                && DateTimeOffset.UtcNow - cached.FetchedAt < StaleCacheLifetime
                && result.Status is ConnectPlatformOperationStatus.Offline
                    or ConnectPlatformOperationStatus.ConnectionFailed
                    or ConnectPlatformOperationStatus.TimedOut
                    or ConnectPlatformOperationStatus.RateLimited)
            {
                result = result with
                {
                    Sources = cached.Result.Sources,
                    FetchedAt = cached.FetchedAt,
                    IsStale = true,
                    Diagnostic = $"{result.Diagnostic} Pokazano zapisane dane z {cached.FetchedAt:O}; wymagają ponownej weryfikacji."
                };
            }
            results.Add(result);
        }

        var validated = await SaveUniqueConfirmedSourceAsync(input, results, cancellationToken);
        await RememberMismatchAsync(input, validated, generation, archiveFingerprint, cacheable, cancellationToken);
        if (diagnostics is not null)
        {
            foreach (var failedLookup in validated.Where(result => result.Status is
                         ConnectPlatformOperationStatus.Offline
                         or ConnectPlatformOperationStatus.TimedOut
                         or ConnectPlatformOperationStatus.ConnectionFailed
                         or ConnectPlatformOperationStatus.InvalidResponse))
            {
                await diagnostics.RecordEventAsync(new DiagnosticEvent
                {
                    Id = string.Empty,
                    Kind = DiagnosticProblemKind.ApiFailure,
                    GameId = input.GameId,
                    GameName = input.GameName,
                    ModIds = [input.ModId],
                    ModNames = [input.ModName],
                    Source = $"CONNECT / {failedLookup.Platform}",
                    WhatHappened = $"Nie udało się potwierdzić źródła moda „{input.ModName}” na platformie {failedLookup.Platform}.",
                    Cause = failedLookup.Diagnostic
                        ?? $"Platforma zwróciła stan {failedLookup.Status}; przyczyna szczegółowa jest niedostępna.",
                    Confidence = DiagnosticCauseConfidence.Unknown,
                    Consequences = "Źródło ani aktualizacja nie zostały potwierdzone; CONNECT nie zmienił plików moda.",
                    PossibleSolutions =
                    [
                        "Sprawdź połączenie i szczegóły odpowiedzi platformy, a następnie ponów CONNECT.",
                        "Nie traktuj nieudanego zapytania jako potwierdzenia źródła lub dostępnej aktualizacji."
                    ],
                    TechnicalDetails = failedLookup.Diagnostic ?? failedLookup.Status.ToString()
                }, cancellationToken);
            }
        }
        return validated;
    }

    private async Task RememberMismatchAsync(
        ConnectDetectionInput input,
        IReadOnlyList<ConnectPlatformLookupResult> results,
        long generation,
        string? archiveFingerprint,
        bool cacheable,
        CancellationToken cancellationToken)
    {
        var identity = (input.GameId, input.ModId);
        var mismatch = ConnectGameCompatibility.DescribeConfirmedMismatch(results, input.GameName, input.ModName);
        var fetchedAt = results
            .Where(result => result.Status == ConnectPlatformOperationStatus.Succeeded && !result.IsStale && !result.IsPartial)
            .Select(result => result.FetchedAt)
            .Where(date => date.HasValue)
            .Min();
        var now = DateTimeOffset.UtcNow;
        var verifiedAt = results
            .Where(result => result.Status == ConnectPlatformOperationStatus.Succeeded && !result.IsStale && !result.IsPartial)
            .SelectMany(result => result.Sources)
            .Where(source => ConnectGameCompatibility.IsConfirmedMismatch(source, input.GameName))
            .Select(source => source.LastVerifiedAt)
            .Where(date => date.HasValue && date <= now && now - date < CacheLifetime)
            .Min();
        if (mismatch is not null && fetchedAt is not null && verifiedAt is not null && cacheable
            && await IsDetectionInputCurrentAsync(input, cancellationToken)
            && (string.IsNullOrWhiteSpace(input.ArchivePath)
                || archiveFingerprint == await ConnectArchiveHasher.TryCalculateSha256Async(input.ArchivePath, cancellationToken))
            && _lookupGenerations.TryGetValue(identity, out var latest) && latest == generation)
        {
            var currentSource = await sources.GetAsync(input.GameId, input.ModId, cancellationToken);
            var currentInput = input with { ExistingSource = currentSource };
            if (currentSource?.Status == ConnectSourceStatus.Confirmed
                && !results.Where(result => result.Status == ConnectPlatformOperationStatus.Succeeded && !result.IsStale && !result.IsPartial)
                    .SelectMany(result => result.Sources)
                    .Any(candidate => ConnectGameCompatibility.IsConfirmedMismatch(candidate, input.GameName)
                        && SameSource(currentSource, candidate)))
                return;
            if (CacheKey(input, ConnectPlatform.Unknown, archiveFingerprint)
                    != CacheKey(currentInput, ConnectPlatform.Unknown, archiveFingerprint)
                && (currentSource?.Status != ConnectSourceStatus.Confirmed
                    || !results.Where(result => result.Status == ConnectPlatformOperationStatus.Succeeded && !result.IsStale && !result.IsPartial)
                        .SelectMany(result => result.Sources)
                        .Any(candidate => candidate.Status == ConnectSourceStatus.Confirmed && SameSource(currentSource, candidate))))
                return;
            var entry = new MismatchEntry(
                CacheKey(currentInput, ConnectPlatform.Unknown, archiveFingerprint), mismatch,
                fetchedAt.Value < verifiedAt.Value ? fetchedAt.Value : verifiedAt.Value, generation);
            _mismatches.AddOrUpdate(identity, entry,
                (_, current) => current.Generation > generation ? current : entry);
        }
    }

    public async Task<string?> GetCachedMismatchAsync(
        Game game, Mod mod, CancellationToken cancellationToken = default)
    {
        if (mod.GameId != game.Id || !_mismatches.TryGetValue((game.Id, mod.Id), out var entry)
            || !_lookupGenerations.TryGetValue((game.Id, mod.Id), out var latest) || entry.Generation != latest
            || DateTimeOffset.UtcNow - entry.FetchedAt >= CacheLifetime || entry.FetchedAt > DateTimeOffset.UtcNow)
            return null;
        var source = await sources.GetAsync(game.Id, mod.Id, cancellationToken);
        var input = new ConnectDetectionInput
        {
            GameId = game.Id, ModId = mod.Id, GameName = game.Name, ModName = mod.Name,
            ArchivePath = mod.ArchivePath,
            ArchiveFileName = string.IsNullOrWhiteSpace(mod.ArchivePath) ? null : Path.GetFileName(mod.ArchivePath),
            Identity = mod.Identity, ExistingSource = source
        };
        var fingerprint = string.IsNullOrWhiteSpace(mod.ArchivePath)
            ? null : await ConnectArchiveHasher.TryCalculateSha256Async(mod.ArchivePath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(mod.ArchivePath) && fingerprint is null)
            return null;
        return entry.Key == CacheKey(input, ConnectPlatform.Unknown, fingerprint)
            && _lookupGenerations.TryGetValue((game.Id, mod.Id), out var current) && current == entry.Generation
                ? entry.Message : null;
    }

    public async Task<IReadOnlyList<ConnectPlatformLookupResult>> FindNexusBatchMatchesAsync(
        IReadOnlyCollection<ConnectDetectionInput> inputs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
            return [];

        var indexedInputs = inputs.ToArray();
        var nexusAdapter = _adapters.OfType<INexusModsConnectAdapter>().SingleOrDefault();
        if (nexusAdapter is null)
        {
            return indexedInputs.Select(_ => new ConnectPlatformLookupResult
            {
                Platform = ConnectPlatform.NexusMods,
                Status = ConnectPlatformOperationStatus.NotConfigured,
                Diagnostic = "Adapter Nexus Mods nie jest zarejestrowany."
            }).ToArray();
        }

        var results = new ConnectPlatformLookupResult?[indexedInputs.Length];
        var missed = new List<(int Index, ConnectDetectionInput Input, string Key, bool Cacheable)>();
        var index = 0;
        foreach (var input in indexedInputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var archiveFingerprint = string.IsNullOrWhiteSpace(input.ArchivePath)
                ? null
                : await ConnectArchiveHasher.TryCalculateSha256Async(input.ArchivePath, cancellationToken);
            var cacheable = string.IsNullOrWhiteSpace(input.ArchivePath) || archiveFingerprint is not null;
            var key = CacheKey(input, ConnectPlatform.NexusMods, archiveFingerprint);
            _cache.TryGetValue(key, out var cached);
            if (cacheable && cached is not null
                && DateTimeOffset.UtcNow - cached.FetchedAt < CacheLifetime)
            {
                results[index] = cached.Result;
            }
            else
            {
                missed.Add((index, input, key, cacheable));
            }
            index++;
        }

        if (missed.Count > 0)
        {
            var queried = await nexusAdapter.FindMatchesAsync(
                missed.Select(item => item.Input).ToArray(),
                cancellationToken);
            if (queried.Count != missed.Count)
                throw new InvalidDataException("Adapter Nexus fileHashes zwrócił niezgodną liczbę wyników.");

            for (var resultIndex = 0; resultIndex < queried.Count; resultIndex++)
            {
                var (originalIndex, input, key, cacheable) = missed[resultIndex];
                var result = queried[resultIndex];
                ValidateAdapterResult(nexusAdapter, input, result);
                if (result.Status == ConnectPlatformOperationStatus.Succeeded)
                {
                    result = result with { FetchedAt = result.FetchedAt ?? DateTimeOffset.UtcNow };
                    if (cacheable)
                        StoreCacheEntry(key, result, result.FetchedAt.Value);
                }
                else if (cacheable
                    && _cache.TryGetValue(key, out var stale)
                    && DateTimeOffset.UtcNow - stale.FetchedAt < StaleCacheLifetime
                    && result.Status is ConnectPlatformOperationStatus.Offline
                        or ConnectPlatformOperationStatus.ConnectionFailed
                        or ConnectPlatformOperationStatus.TimedOut
                        or ConnectPlatformOperationStatus.RateLimited)
                {
                    result = result with
                    {
                        Sources = stale.Result.Sources,
                        FetchedAt = stale.FetchedAt,
                        IsStale = true,
                        Diagnostic = $"{result.Diagnostic} Pokazano zapisane dane z {stale.FetchedAt:O}; wymagają ponownej weryfikacji."
                    };
                }
                results[originalIndex] = result;
            }
        }

        var completed = new ConnectPlatformLookupResult[results.Length];
        for (var resultIndex = 0; resultIndex < results.Length; resultIndex++)
        {
            var result = results[resultIndex]
                ?? throw new InvalidDataException("Nie zwrócono wyniku CONNECT dla moda.");
            completed[resultIndex] = (await SaveUniqueConfirmedSourceAsync(
                indexedInputs[resultIndex],
                [result],
                cancellationToken))[0];
        }
        return completed;
    }

    public async Task<IReadOnlyList<ConnectPlatformLookupResult>> FindDependencyMatchesAsync(
        ModDependencyCheckResult result,
        string? targetIdentifier,
        string? gameName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(targetIdentifier))
            return [];

        var candidates = BuildDependencySourceCandidates(
            result,
            targetIdentifier,
            gameName);
        if (candidates.Count == 0)
        {
            return [new ConnectPlatformLookupResult
            {
                Platform = ConnectPlatform.Unknown,
                Status = ConnectPlatformOperationStatus.InsufficientEvidence,
                Diagnostic = $"Identyfikator „{targetIdentifier}” nie jest identyfikatorem pakietu ani zweryfikowanym adresem platformy. CONNECT nie dopasowuje pluginów po podobieństwie nazw."
            }];
        }
        var results = new List<ConnectPlatformLookupResult>(candidates.Count);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var adapter = _adapters.SingleOrDefault(item => item.Platform == candidate.Platform);
            if (adapter is null)
            {
                results.Add(new ConnectPlatformLookupResult
                {
                    Platform = candidate.Platform,
                    Status = ConnectPlatformOperationStatus.NotConfigured,
                    Diagnostic = "Brak zarejestrowanego adaptera platformy."
                });
                continue;
            }

            var cacheKey = "dependency:" + CacheKey(candidate.Input, candidate.Platform, null);
            if (_cache.TryGetValue(cacheKey, out var cached)
                && DateTimeOffset.UtcNow - cached.FetchedAt < CacheLifetime)
            {
                results.Add(cached.Result);
                continue;
            }
            var lookup = await adapter.FindMatchesAsync(candidate.Input, cancellationToken);
            ValidateAdapterResult(adapter, candidate.Input, lookup);
            if (lookup.Status == ConnectPlatformOperationStatus.Succeeded)
            {
                lookup = lookup with { FetchedAt = lookup.FetchedAt ?? DateTimeOffset.UtcNow };
                StoreCacheEntry(cacheKey, lookup, lookup.FetchedAt.Value);
            }
            results.Add(lookup);
        }
        return results;
    }

    private static IReadOnlyList<(ConnectPlatform Platform, ConnectDetectionInput Input)>
        BuildDependencySourceCandidates(
            ModDependencyCheckResult result,
            string targetIdentifier,
            string? gameName)
    {
        var candidates = new List<(ConnectPlatform, ConnectDetectionInput)>();
        var modId = Guid.Empty;

        if (TryParsePlatformUrl(targetIdentifier, out var platform, out var gameId, out var modIdText,
                out var packageId))
        {
            var source = new ModConnectSource
            {
                ModId = modId,
                GameId = result.GameId,
                Platform = platform,
                PlatformGameId = gameId,
                PlatformModId = modIdText,
                PackageId = packageId,
                Name = targetIdentifier,
                Status = ConnectSourceStatus.Potential,
                RecognitionMethod = ConnectRecognitionMethod.EmbeddedPlatformUrl
            };
            candidates.Add((platform, DependencyInput(result, source, targetIdentifier, gameName)));
        }
        else if (result.TargetKind == ModDependencyTargetKind.Package
            && targetIdentifier.Contains('-', StringComparison.Ordinal)
            && !targetIdentifier.Contains('/', StringComparison.Ordinal))
        {
            var source = new ModConnectSource
            {
                ModId = modId,
                GameId = result.GameId,
                Platform = ConnectPlatform.Thunderstore,
                PackageId = targetIdentifier,
                PlatformModId = targetIdentifier,
                Name = targetIdentifier,
                Status = ConnectSourceStatus.Potential,
                RecognitionMethod = ConnectRecognitionMethod.PlatformManifest
            };
            candidates.Add((ConnectPlatform.Thunderstore,
                DependencyInput(result, source, targetIdentifier, gameName)));
        }
        return candidates;
    }

    private static ConnectDetectionInput DependencyInput(
        ModDependencyCheckResult result,
        ModConnectSource source,
        string targetIdentifier,
        string? gameName) =>
        new()
        {
            ModId = result.DeclaringModId,
            GameId = result.GameId,
            GameName = gameName ?? "Nieznana gra",
            ModName = targetIdentifier,
            ExistingSource = source,
            RequiredDependencyVersion = result.VersionConstraintKind is
                ModDependencyVersionConstraintKind.Exact or ModDependencyVersionConstraintKind.Minimum
                    ? result.RequiredVersion : null
        };

    private static bool TryParsePlatformUrl(
        string value,
        out ConnectPlatform platform,
        out string? gameId,
        out string? modId,
        out string? packageId)
    {
        platform = ConnectPlatform.Unknown;
        gameId = null;
        modId = null;
        packageId = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();
        if (segments.Length is 3 or 4)
        {
            var candidateGame = segments.Length == 3 ? segments[0] : segments[1];
            var candidateMod = segments[^1];
            if (ConnectOfficialPageValidator.TryValidate(
                ConnectPlatform.NexusMods, candidateGame, candidateMod, null, value, out _))
            {
                platform = ConnectPlatform.NexusMods;
                gameId = candidateGame;
                modId = candidateMod;
                return true;
            }
            if (segments.Length == 4 && ConnectOfficialPageValidator.TryValidate(
                ConnectPlatform.ModIo, segments[1], segments[3], null, value, out _))
            {
                platform = ConnectPlatform.ModIo;
                gameId = segments[1];
                modId = segments[3];
                return true;
            }
        }
        if (segments.Length is 3 or 5)
        {
            var candidateGame = segments.Length == 5 ? segments[1] : null;
            var candidatePackage = $"{segments[^2]}-{segments[^1]}";
            if (ConnectOfficialPageValidator.TryValidate(
                ConnectPlatform.Thunderstore, candidateGame, candidatePackage, candidatePackage, value, out _))
            {
                platform = ConnectPlatform.Thunderstore;
                gameId = candidateGame;
                packageId = candidatePackage;
                modId = packageId;
                return true;
            }
        }
        return false;
    }

    public async Task<ConnectPlatformLookupResult> RefreshSourceAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var source = input.ExistingSource;
        if (source is null
            || source.Status is not (ConnectSourceStatus.Confirmed or ConnectSourceStatus.Manual)
            || source.Platform == ConnectPlatform.Unknown)
        {
            return new ConnectPlatformLookupResult
            {
                Platform = source?.Platform ?? ConnectPlatform.Unknown,
                Status = ConnectPlatformOperationStatus.InsufficientEvidence,
                Diagnostic = "Aktualizacje można sprawdzać wyłącznie dla potwierdzonego lub ręcznego źródła CONNECT."
            };
        }

        var identity = (input.GameId, input.ModId);
        var generation = Interlocked.Increment(ref _nextLookupGeneration);
        _lookupGenerations.AddOrUpdate(identity, generation, (_, previous) => Math.Max(previous, generation));
        var archiveFingerprint = string.IsNullOrWhiteSpace(input.ArchivePath)
            ? null : await ConnectArchiveHasher.TryCalculateSha256Async(input.ArchivePath, cancellationToken);
        var cacheable = string.IsNullOrWhiteSpace(input.ArchivePath) || archiveFingerprint is not null;
        var adapter = _adapters.SingleOrDefault(candidate => candidate.Platform == source.Platform);
        if (adapter is null)
        {
            return new ConnectPlatformLookupResult
            {
                Platform = source.Platform,
                Status = ConnectPlatformOperationStatus.NotConfigured,
                Diagnostic = $"Brak adaptera CONNECT dla platformy {source.Platform}."
            };
        }

        var cacheKey = SourceRefreshCacheKey(input, source);
        if (_cache.TryGetValue(cacheKey, out var cached)
            && DateTimeOffset.UtcNow - cached.FetchedAt < CacheLifetime)
        {
            if (source.Status != ConnectSourceStatus.Manual)
                await RememberMismatchAsync(input, [cached.Result], generation, archiveFingerprint, cacheable, cancellationToken);
            return cached.Result;
        }

        var result = await adapter.FindMatchesAsync(input, cancellationToken);
        ValidateAdapterResult(adapter, input, result);
        if (result.Status != ConnectPlatformOperationStatus.Succeeded)
            return result;

        var exactSources = result.Sources
            .Where(candidate => SameSource(source, candidate))
            .ToArray();
        if (exactSources.Length != 1)
        {
            return new ConnectPlatformLookupResult
            {
                Platform = source.Platform,
                Status = exactSources.Length == 0 && result.Sources.Count == 0
                    ? ConnectPlatformOperationStatus.NotFound
                    : exactSources.Length == 0
                        ? ConnectPlatformOperationStatus.InvalidResponse
                    : ConnectPlatformOperationStatus.InsufficientEvidence,
                Diagnostic = exactSources.Length == 0 && result.Sources.Count == 0
                    ? "Platforma nie zweryfikowała już przypisanego identyfikatora moda."
                    : exactSources.Length == 0
                        ? "Platforma zwróciła źródło niezgodne z zapisanym identyfikatorem."
                    : "Platforma zwróciła więcej niż jedno źródło dla zapisanego identyfikatora."
            };
        }

        result = result with { Sources = exactSources };
        var fetchedAt = result.FetchedAt ?? DateTimeOffset.UtcNow;
        result = result with { FetchedAt = fetchedAt };
        StoreCacheEntry(cacheKey, result, fetchedAt);
        if (source.Status != ConnectSourceStatus.Manual)
            await RememberMismatchAsync(input, [result], generation, archiveFingerprint, cacheable, cancellationToken);
        return result;
    }

    public Task SetManualSourceAsync(
        ModConnectSource source,
        CancellationToken cancellationToken = default) =>
        sources.SetManualSourceAsync(
            ConnectSourceFactory.NormalizeManualSource(source),
            cancellationToken);

    private static string SourceRefreshCacheKey(
        ConnectDetectionInput input,
        ModConnectSource source)
    {
        var value = string.Join(
            "\n",
            "source-refresh",
            input.GameId,
            input.ModId,
            source.Platform,
            source.PlatformGameId,
            source.PlatformModId,
            source.PackageId,
            source.DownloadedFileId,
            source.InstalledVersion,
            source.ModPageUrl,
            source.Status);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static bool SameSource(ModConnectSource expected, ModConnectSource actual) =>
        actual.Platform == expected.Platform
        && actual.GameId == expected.GameId
        && actual.ModId == expected.ModId
        && SamePlatformGameId(expected, actual)
        && SameIdentifier(expected.PlatformModId, actual.PlatformModId)
        && (string.IsNullOrWhiteSpace(expected.PackageId)
            || SameIdentifier(expected.PackageId, actual.PackageId));

    private static bool SamePlatformGameId(ModConnectSource expected, ModConnectSource actual) =>
        SameIdentifier(expected.PlatformGameId, actual.PlatformGameId)
        || expected.Platform == ConnectPlatform.NexusMods
        && !string.IsNullOrWhiteSpace(expected.PlatformGameId)
        && !long.TryParse(expected.PlatformGameId, out _)
        && Uri.TryCreate(actual.ModPageUrl, UriKind.Absolute, out var page)
        && page.Host.EndsWith("nexusmods.com", StringComparison.OrdinalIgnoreCase)
        && page.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() is { } domain
        && string.Equals(domain, expected.PlatformGameId, StringComparison.OrdinalIgnoreCase);

    private static bool SameIdentifier(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static string CacheKey(
        ConnectDetectionInput input,
        ConnectPlatform platform,
        string? archiveFingerprint)
    {
        var archiveVersion = string.Empty;
        if (!string.IsNullOrWhiteSpace(input.ArchivePath))
        {
            var info = new FileInfo(input.ArchivePath);
            if (info.Exists)
            {
                archiveVersion = $"{Path.GetFullPath(input.ArchivePath)}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            }
        }

        var value = string.Join(
            "\n",
            platform,
            input.GameId,
            input.GameName,
            input.ModId,
            input.ModName,
            input.ArchiveFileName ?? (string.IsNullOrWhiteSpace(input.ArchivePath) ? null : Path.GetFileName(input.ArchivePath)),
            input.RequiredDependencyVersion,
            archiveFingerprint,
            JsonSerializer.Serialize(input.Identity),
            JsonSerializer.Serialize(input.ExistingSource),
            archiveVersion);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private void StoreCacheEntry(string key, ConnectPlatformLookupResult result, DateTimeOffset fetchedAt)
    {
        _cache[key] = new CacheEntry(result, fetchedAt);
        var excess = _cache.Count - MaximumCacheEntries;
        if (excess <= 0)
            return;

        foreach (var oldKey in _cache
                     .OrderBy(entry => entry.Value.FetchedAt)
                     .Take(excess)
                     .Select(entry => entry.Key))
        {
            _cache.TryRemove(oldKey, out _);
        }
    }

    private async Task<IReadOnlyList<ConnectPlatformLookupResult>> SaveUniqueConfirmedSourceAsync(
        ConnectDetectionInput input,
        IReadOnlyList<ConnectPlatformLookupResult> results,
        CancellationToken cancellationToken)
    {
        var candidates = new List<(int ResultIndex, int SourceIndex, ModConnectSource Source)>();
        for (var resultIndex = 0; resultIndex < results.Count; resultIndex++)
        {
            var result = results[resultIndex];
            if (result.Status != ConnectPlatformOperationStatus.Succeeded || result.IsStale)
                continue;

            for (var sourceIndex = 0; sourceIndex < result.Sources.Count; sourceIndex++)
            {
                var source = result.Sources[sourceIndex];
                if (source.Status == ConnectSourceStatus.Confirmed)
                    candidates.Add((resultIndex, sourceIndex, source));
            }
        }

        if (candidates.Count == 0)
            return results;
        if (candidates.Count > 1)
        {
            return DemoteConfirmedSources(
                results,
                "Wiele platform zweryfikowało różne źródła; Relay nie wybrał jednego automatycznie.");
        }

        var candidate = candidates[0];
        var current = await IsDetectionInputCurrentAsync(input, cancellationToken);
        var saved = current
            && await sources.SaveVerifiedSourceAsync(candidate.Source, cancellationToken);
        if (saved)
            return results;

        return DemoteConfirmedSources(
            results,
            current
                ? "Potwierdzone źródło nie zastąpiło istniejącego lub ręcznego przypisania."
                : "Mod lub archiwum zmieniło się podczas sprawdzania; wynik nie został zapisany.");
    }

    private async Task<bool> IsDetectionInputCurrentAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken)
    {
        var current = (await mods.GetByGameAsync(input.GameId, cancellationToken))
            .FirstOrDefault(mod => mod.Id == input.ModId);
        if (current is null || current.GameId != input.GameId)
            return false;
        if (current.Identity is not null
            && !ModIdentityAnalyzer.IsArchiveCurrent(current.Identity, current))
        {
            return false;
        }

        if (!SamePath(current.ArchivePath, input.ArchivePath))
            return false;
        if (current.Identity is null || input.Identity is null)
            return current.Identity is null && input.Identity is null;

        return string.Equals(
                current.Identity.ArchiveSha256,
                input.Identity.ArchiveSha256,
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(current.Identity.OriginalId, input.Identity.OriginalId, StringComparison.Ordinal)
            && string.Equals(current.Identity.Version, input.Identity.Version, StringComparison.Ordinal)
            && string.Equals(current.Identity.SourceOrigin, input.Identity.SourceOrigin, StringComparison.Ordinal);
    }

    private static bool SamePath(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
            return string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(second);

        return string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static IReadOnlyList<ConnectPlatformLookupResult> DemoteConfirmedSources(
        IReadOnlyList<ConnectPlatformLookupResult> results,
        string diagnostic) =>
        results.Select(result =>
        {
            var sources = result.Sources.Select(source =>
                source.Status == ConnectSourceStatus.Confirmed
                    ? source with
                    {
                        Status = ConnectSourceStatus.Potential,
                        Evidence = source.Evidence.Append(new ConnectSourceEvidence
                        {
                            Kind = "AmbiguousOrUnpersistedDetection",
                            Value = diagnostic,
                            Confidence = ModIdentityConfidence.Inferred
                        }).ToArray()
                    }
                    : source).ToArray();
            return result with
            {
                Sources = sources,
                Diagnostic = string.IsNullOrWhiteSpace(result.Diagnostic)
                    ? diagnostic
                    : $"{result.Diagnostic} {diagnostic}"
            };
        }).ToArray();

    private static void ValidateAdapterResult(
        IConnectPlatformAdapter adapter,
        ConnectDetectionInput input,
        ConnectPlatformLookupResult result)
    {
        if (result.Platform != adapter.Platform)
            throw new InvalidDataException(
                $"Adapter CONNECT {adapter.GetType().Name} zwrócił wynik dla innej platformy.");
        if (result.Sources.Any(source =>
                source.Platform != adapter.Platform
                || source.GameId != input.GameId
                || source.ModId != input.ModId))
        {
            throw new InvalidDataException(
                $"Adapter CONNECT {adapter.GetType().Name} zwrócił źródło spoza bieżącej gry, moda lub platformy.");
        }
    }

    private sealed record CacheEntry(ConnectPlatformLookupResult Result, DateTimeOffset FetchedAt);
    private sealed record MismatchEntry(string Key, string Message, DateTimeOffset FetchedAt, long Generation);
}
