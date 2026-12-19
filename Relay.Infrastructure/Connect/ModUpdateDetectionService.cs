using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Connect;

public sealed class ModUpdateDetectionService(
    IGameRepository games,
    IModRepository mods,
    IModConnectSourceRepository sources,
    IConnectService connect,
    IModUpdateDetectionRepository updates,
    IOperationLogger? logger = null,
    IGameMismatchEvidence? gameMismatchEvidence = null,
    IDiagnosticsService? diagnostics = null) : IModUpdateDetectionService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(60);

    public Task BeginApplicationSessionAsync(CancellationToken cancellationToken = default) =>
        updates.BeginApplicationSessionAsync(cancellationToken);

    public async Task<ModUpdateCheckResult> CheckModAsync(
        Guid gameId,
        Guid modId,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        using var apiMeasurement = ConnectApiClient.BeginRequestMeasurement();
        return await DiagnosticsPerformanceTracker.MeasureAsync(
            diagnostics,
            logger,
            "UPDATE CENTER",
            "CheckMod",
            null,
            () => CheckModCoreAsync(gameId, modId, force, cancellationToken),
            cancellationToken,
            gameIdOverride: gameId,
            apiRequestCountProvider: () => apiMeasurement.RequestCount);
    }

    private async Task<ModUpdateCheckResult> CheckModCoreAsync(
        Guid gameId,
        Guid modId,
        bool force,
        CancellationToken cancellationToken)
    {
        var game = (await games.GetAllAsync(cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == gameId)
            ?? throw new KeyNotFoundException($"Nie znaleziono gry {gameId} dla weryfikacji aktualizacji.");
        var mod = (await mods.GetByGameAsync(gameId, cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == modId)
            ?? throw new KeyNotFoundException($"Nie znaleziono moda {modId} w grze {gameId}.");
        var source = await sources.GetAsync(gameId, modId, cancellationToken);
        var installedVersion = GetInstalledVersion(mod, source);
        var sourceSignature = CreateSourceSignature(source);
        var previous = await updates.GetAsync(gameId, modId, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        if (gameMismatchEvidence is not null
            && await gameMismatchEvidence.GetCachedMismatchAsync(game, mod, cancellationToken) is { } mismatch)
        {
            return new ModUpdateCheckResult
            {
                GameId = gameId, ModId = modId, SourceSignature = sourceSignature,
                InstalledVersion = installedVersion, Status = ModUpdateStatus.Incompatible,
                GameCompatibility = ModUpdateCompatibility.Incompatible,
                LoaderCompatibility = ModUpdateCompatibility.Unknown,
                Diagnostic = mismatch, LastAttemptAt = now
            };
        }

        if (!force
            && previous is not null
            && previous.SourceSignature == sourceSignature
            && string.Equals(previous.InstalledVersion, installedVersion, StringComparison.Ordinal)
            && now - previous.LastAttemptAt < CheckInterval)
        {
            return previous;
        }

        if (source is null
            || source.Status is not (ConnectSourceStatus.Confirmed or ConnectSourceStatus.Manual)
            || source.Platform == ConnectPlatform.Unknown)
        {
            var unknown = new ModUpdateCheckResult
            {
                GameId = gameId,
                ModId = modId,
                SourceSignature = sourceSignature,
                InstalledVersion = installedVersion,
                Status = ModUpdateStatus.Unknown,
                GameCompatibility = ModUpdateCompatibility.Unknown,
                LoaderCompatibility = ModUpdateCompatibility.Unknown,
                Diagnostic = "Brak wiarygodnego źródła CONNECT; nie wykonano zapytania do platform.",
                LastAttemptAt = now,
                LastSuccessfulCheckAt = previous?.SourceSignature == sourceSignature
                    ? previous.LastSuccessfulCheckAt
                    : null
            };
            await updates.SaveAsync(unknown, null, cancellationToken);
            return unknown;
        }

        if (string.IsNullOrWhiteSpace(installedVersion))
        {
            var unknown = CreateUnknown(
                gameId,
                modId,
                sourceSignature,
                installedVersion,
                "Nie znaleziono wiarygodnej wersji zainstalowanej moda.",
                now,
                lastSuccessfulCheckAt: null);
            await updates.SaveAsync(unknown, null, cancellationToken);
            return unknown;
        }

        var input = new ConnectDetectionInput
        {
            GameId = gameId,
            GameName = game.Name,
            ModId = modId,
            ModName = mod.Name,
            ArchivePath = mod.ArchivePath,
            ArchiveFileName = string.IsNullOrWhiteSpace(mod.ArchivePath) ? null : Path.GetFileName(mod.ArchivePath),
            Identity = mod.Identity,
            ExistingSource = source
        };
        ConnectPlatformLookupResult lookup;
        try
        {
            lookup = await connect.RefreshSourceAsync(input, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (logger is not null)
            {
                await logger.WriteAsync(
                    "WARNING",
                    $"CONNECT update check failed for mod {modId}: {exception.GetType().Name}",
                    cancellationToken);
            }
            lookup = new ConnectPlatformLookupResult
            {
                Platform = source.Platform,
                Status = ConnectPlatformOperationStatus.ConnectionFailed,
                Diagnostic = $"Weryfikacja platformy zakończyła się błędem ({exception.GetType().Name})."
            };
        }
        if (diagnostics is not null && lookup.Status is
            ConnectPlatformOperationStatus.Offline
            or ConnectPlatformOperationStatus.TimedOut
            or ConnectPlatformOperationStatus.ConnectionFailed
            or ConnectPlatformOperationStatus.InvalidResponse)
        {
            await diagnostics.RecordEventAsync(new DiagnosticEvent
            {
                Id = string.Empty,
                Kind = DiagnosticProblemKind.ApiFailure,
                GameId = gameId,
                GameName = game.Name,
                ModIds = [modId],
                ModNames = [mod.Name],
                Source = $"UPDATE CENTER / CONNECT / {lookup.Platform}",
                WhatHappened = $"Nie udało się sprawdzić aktualizacji moda „{mod.Name}”.",
                Cause = lookup.Diagnostic
                    ?? $"CONNECT zwrócił {lookup.Status}; przyczyna szczegółowa jest niedostępna.",
                Confidence = DiagnosticCauseConfidence.Unknown,
                Consequences = "Stan aktualizacji pozostaje niepotwierdzony; Relay nie pobrał ani nie zastosował plików.",
                PossibleSolutions =
                [
                    "Sprawdź połączenie lub dostępność platformy i ponów weryfikację.",
                    "Nie traktuj nieudanego zapytania jako informacji o dostępnej aktualizacji."
                ],
                TechnicalDetails = lookup.Diagnostic ?? lookup.Status.ToString()
            }, cancellationToken);
        }
        var currentSource = await sources.GetAsync(gameId, modId, cancellationToken);
        var currentMod = (await mods.GetByGameAsync(gameId, cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == modId);
        if (currentMod is null
            || CreateSourceSignature(currentSource) != sourceSignature
            || !string.Equals(GetInstalledVersion(currentMod, currentSource), installedVersion, StringComparison.Ordinal))
        {
            var stale = CreateUnknown(
                gameId,
                modId,
                CreateSourceSignature(currentSource),
                GetInstalledVersion(currentMod ?? mod, currentSource),
                "Wersja moda lub przypisane źródło zmieniło się podczas sprawdzania; wynik nie został wykorzystany.",
                now,
                lastSuccessfulCheckAt: null);
            await updates.SaveAsync(stale, null, cancellationToken);
            return stale;
        }

        if (gameMismatchEvidence is not null
            && await gameMismatchEvidence.GetCachedMismatchAsync(game, currentMod, cancellationToken) is { } refreshedMismatch)
        {
            return new ModUpdateCheckResult
            {
                GameId = gameId, ModId = modId, SourceSignature = sourceSignature,
                InstalledVersion = installedVersion, Status = ModUpdateStatus.Incompatible,
                GameCompatibility = ModUpdateCompatibility.Incompatible,
                LoaderCompatibility = ModUpdateCompatibility.Unknown,
                Diagnostic = refreshedMismatch, LastAttemptAt = now
            };
        }

        if (lookup.Status == ConnectPlatformOperationStatus.NotFound)
        {
            var unavailable = new ModUpdateCheckResult
            {
                GameId = gameId,
                ModId = modId,
                SourceSignature = sourceSignature,
                InstalledVersion = installedVersion,
                Status = ModUpdateStatus.Unavailable,
                Diagnostic = lookup.Diagnostic ?? "Platforma nie udostępnia już przypisanego moda lub pliku.",
                LastAttemptAt = now,
                LastSuccessfulCheckAt = now
            };
            await updates.SaveAsync(unavailable, null, cancellationToken);
            return unavailable;
        }

        if (lookup.Status != ConnectPlatformOperationStatus.Succeeded)
        {
            var failed = CreateFailed(previous, gameId, modId, sourceSignature, installedVersion, lookup, now);
            await updates.SaveAsync(failed, null, cancellationToken);
            return failed;
        }

        var exactSources = lookup.Sources
            .Where(candidate => SameSource(source, candidate))
            .ToArray();
        if (exactSources.Length != 1)
        {
            var unknown = CreateUnknown(
                gameId,
                modId,
                sourceSignature,
                installedVersion,
                exactSources.Length == 0
                    ? "API nie zwróciło źródła zgodnego z zapisanymi identyfikatorami."
                    : "API zwróciło niejednoznaczne źródła dla zapisanych identyfikatorów.",
                now,
                lastSuccessfulCheckAt: now);
            await updates.SaveAsync(unknown, null, cancellationToken);
            return unknown;
        }

        var refreshedSource = exactSources[0];
        var evaluated = Evaluate(
            game,
            mod,
            source,
            refreshedSource,
            installedVersion,
            lookup,
            sourceSignature,
            now);
        var notification = evaluated.Status == ModUpdateStatus.UpdateAvailable
            ? CreateNotification(game, mod, refreshedSource, evaluated, now)
            : null;
        await updates.SaveAsync(evaluated, notification, cancellationToken);
        return evaluated;
    }

    public async Task CheckDueAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        CancellationToken cancellationToken = default)
    {
        foreach (var mod in gameMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mod.GameId != game.Id)
                throw new InvalidDataException("Weryfikacja aktualizacji otrzymała moda z innej gry.");
            if (!mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                && !mod.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            await CheckModAsync(game.Id, mod.Id, cancellationToken: cancellationToken);
        }
    }

    public async Task<IReadOnlyList<ModUpdateNotification>> GetActiveNotificationsAsync(
        CancellationToken cancellationToken = default)
    {
        var persisted = await updates.GetActiveNotificationsAsync(cancellationToken);
        var gameMap = (await games.GetAllAsync(cancellationToken))
            .ToDictionary(game => game.Id);
        var modsByGame = new Dictionary<Guid, IReadOnlyList<Mod>>();
        var current = new List<ModUpdateNotification>();
        foreach (var notification in persisted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!gameMap.ContainsKey(notification.GameId))
                continue;
            if (!modsByGame.TryGetValue(notification.GameId, out var gameMods))
            {
                gameMods = await mods.GetByGameAsync(notification.GameId, cancellationToken);
                modsByGame.Add(notification.GameId, gameMods);
            }

            var mod = gameMods.FirstOrDefault(candidate => candidate.Id == notification.ModId);
            var source = await sources.GetAsync(notification.GameId, notification.ModId, cancellationToken);
            if (mod is null
                || (!mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                    && !mod.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase))
                || CreateSourceSignature(source) != notification.SourceSignature
                || !string.Equals(
                    GetInstalledVersion(mod, source),
                    notification.InstalledVersion,
                    StringComparison.Ordinal))
            {
                await updates.InvalidateAsync(
                    notification.GameId,
                    notification.ModId,
                    cancellationToken);
                continue;
            }
            if (gameMismatchEvidence is not null
                && await gameMismatchEvidence.GetCachedMismatchAsync(
                    gameMap[notification.GameId], mod, cancellationToken) is not null)
                continue;
            var hasVerifiedPage = source is not null
                && source.Platform == notification.Platform
                && source.Status is ConnectSourceStatus.Confirmed or ConnectSourceStatus.Manual
                && string.Equals(source.ModPageUrl, notification.UpdateUrl, StringComparison.Ordinal)
                && ConnectOfficialPageValidator.TryValidate(
                    source.Platform, source.PlatformGameId, source.PlatformModId,
                    source.PackageId, source.ModPageUrl, out _);
            current.Add(hasVerifiedPage ? notification : notification with { UpdateUrl = null });
        }
        return current;
    }

    public Task<bool> MarkNotificationReadAsync(
        string notificationId,
        CancellationToken cancellationToken = default) =>
        updates.MarkNotificationReadAsync(notificationId, cancellationToken);

    public Task InvalidateAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default) =>
        updates.InvalidateAsync(gameId, modId, cancellationToken);

    private static ModUpdateCheckResult Evaluate(
        Game game,
        Mod mod,
        ModConnectSource source,
        ModConnectSource refreshed,
        string installedVersion,
        ConnectPlatformLookupResult lookup,
        string sourceSignature,
        DateTimeOffset now)
    {
        var files = refreshed.Files
            .Where(file => !string.IsNullOrWhiteSpace(file.Version))
            .ToArray();
        if (files.Length == 0)
        {
            return CreateUnknown(
                game.Id,
                mod.Id,
                sourceSignature,
                installedVersion,
                "Platforma nie zwróciła wersji ani plików porównywalnych z instalacją.",
                now,
                lastSuccessfulCheckAt: now);
        }

        if (!UpdateVersion.TryParse(installedVersion, out var installed))
        {
            return CreateUnknown(
                game.Id,
                mod.Id,
                sourceSignature,
                installedVersion,
                "Format zainstalowanej wersji nie pozwala na bezpieczne porównanie.",
                now,
                lastSuccessfulCheckAt: now);
        }

        var installedFile = FindInstalledFile(source, files, installedVersion);
        if (installedFile is null)
        {
            return CreateUnknown(
                game.Id,
                mod.Id,
                sourceSignature,
                installedVersion,
                "Nie można dopasować zainstalowanej wersji do jednoznacznego pliku źródłowego.",
                now,
                lastSuccessfulCheckAt: now);
        }

        if (source.Platform == ConnectPlatform.Thunderstore && installedFile.IsDeprecated == true)
        {
            return CreateResult(
                game.Id,
                mod.Id,
                sourceSignature,
                installedVersion,
                ModUpdateStatus.Unavailable,
                "Pakiet Thunderstore jest oznaczony jako wycofany.",
                now,
                lastSuccessfulCheckAt: now);
        }

        var candidates = new List<(ConnectRemoteFile File, UpdateVersion Version)>();
        var hasUncomparedCandidate = false;
        var hasUnavailableCandidate = false;
        (ConnectRemoteFile File, UpdateVersion Version)? incompatibleCandidate = null;
        foreach (var file in files)
        {
            if (file.Id == installedFile.Id)
                continue;

            var fileCompatibility = GetFileCompatibility(source.Platform, file);
            if (fileCompatibility == ModUpdateCompatibility.Incompatible)
            {
                if (UpdateVersion.TryParse(file.Version!, out var incompatibleVersion)
                    && !incompatibleVersion.IsPrerelease
                    && incompatibleVersion.CompareTo(installed) > 0)
                {
                    if (incompatibleCandidate is null
                        || incompatibleVersion.CompareTo(incompatibleCandidate.Value.Version) > 0)
                    {
                        incompatibleCandidate = (file, incompatibleVersion);
                    }
                }
                continue;
            }
            if (fileCompatibility == ModUpdateCompatibility.Unknown)
            {
                if (UpdateVersion.TryParse(file.Version!, out var unknownVersion)
                    && unknownVersion.CompareTo(installed) > 0)
                {
                    hasUncomparedCandidate = true;
                }
                continue;
            }
            if (file.IsActive == false || file.IsDeprecated == true)
            {
                if (UpdateVersion.TryParse(file.Version!, out var unavailableVersion)
                    && unavailableVersion.CompareTo(installed) > 0)
                {
                    hasUnavailableCandidate = true;
                }
                else
                {
                    hasUncomparedCandidate = true;
                }
                continue;
            }

            var sameVariant = source.Platform == ConnectPlatform.NexusMods
                ? SameNexusVariant(installedFile, file)
                : true;
            if (sameVariant is null)
            {
                if (UpdateVersion.TryParse(file.Version!, out var unknownVariantVersion)
                    && unknownVariantVersion.CompareTo(installed) > 0)
                {
                    hasUncomparedCandidate = true;
                }
                continue;
            }
            if (sameVariant == false)
                continue;

            if (!UpdateVersion.TryParse(file.Version!, out var parsed))
            {
                hasUncomparedCandidate = true;
                continue;
            }
            if (!parsed.IsPrerelease && parsed.CompareTo(installed) > 0)
                candidates.Add((file, parsed));
        }

        if (lookup.IsPartial && source.Platform != ConnectPlatform.Thunderstore && candidates.Count == 0)
            hasUncomparedCandidate = true;

        var newest = candidates
            .OrderByDescending(candidate => candidate.Version)
            .FirstOrDefault();
        if (newest.File is null)
        {
            if (hasUncomparedCandidate)
            {
                return CreateUnknown(
                    game.Id,
                    mod.Id,
                    sourceSignature,
                    installedVersion,
                    "Dostępne dane nie pozwalają potwierdzić, czy istnieje nowszy plik tego samego wariantu.",
                    now,
                    lastSuccessfulCheckAt: now);
            }
            if (incompatibleCandidate is { } incompatible)
            {
                return new ModUpdateCheckResult
                {
                    GameId = game.Id,
                    ModId = mod.Id,
                    SourceSignature = sourceSignature,
                    InstalledVersion = installedVersion,
                    Status = ModUpdateStatus.Incompatible,
                    AvailableVersion = incompatible.File.Version,
                    AvailableFileId = incompatible.File.Id,
                    AvailableAt = incompatible.File.UpdatedAt ?? incompatible.File.CreatedAt,
                    Changelog = incompatible.File.Changelog,
                    UpdateUrl = refreshed.ModPageUrl,
                    GameCompatibility = ModUpdateCompatibility.Compatible,
                    LoaderCompatibility = ModUpdateCompatibility.Unknown,
                    Diagnostic = "Nowsze pliki znalezione na platformie są oznaczone jako niezgodne z platformą Windows.",
                    LastAttemptAt = now,
                    LastSuccessfulCheckAt = now
                };
            }
            if (hasUnavailableCandidate)
            {
                return CreateResult(
                    game.Id,
                    mod.Id,
                    sourceSignature,
                    installedVersion,
                    ModUpdateStatus.Unavailable,
                    "Nowszy plik istnieje, ale platforma oznacza go jako nieaktywny lub wycofany.",
                    now,
                    lastSuccessfulCheckAt: now);
            }
            return CreateResult(
                game.Id,
                mod.Id,
                sourceSignature,
                installedVersion,
                ModUpdateStatus.UpToDate,
                "Nie znaleziono nowszej stabilnej wersji tego wariantu.",
                now,
                lastSuccessfulCheckAt: now,
                gameCompatibility: ModUpdateCompatibility.Compatible,
                loaderCompatibility: GetLoaderCompatibility(mod.Identity?.RequiredModLoader, []));
        }

        var versionInfo = refreshed.AvailableVersions.FirstOrDefault(version =>
            string.Equals(version.FileId, newest.File.Id, StringComparison.OrdinalIgnoreCase)
            || (source.Platform == ConnectPlatform.Thunderstore
                && string.Equals(version.Version, newest.File.Version, StringComparison.OrdinalIgnoreCase)));
        var loaderCompatibility = GetLoaderCompatibility(
            mod.Identity?.RequiredModLoader,
            versionInfo?.Dependencies ?? []);
        var status = ModUpdateStatus.UpdateAvailable;
        var diagnostic = loaderCompatibility switch
        {
            ModUpdateCompatibility.Incompatible =>
                "Wykryto nowszą wersję; jej wymagany mod loader różni się od wykrytego loadera.",
            ModUpdateCompatibility.Unknown =>
                "Wykryto nowszą wersję; zgodność z wymaganym mod loaderem nie jest potwierdzona.",
            _ => "Wykryto nowszą stabilną wersję tego moda i wariantu."
        };
        return new ModUpdateCheckResult
        {
            GameId = game.Id,
            ModId = mod.Id,
            SourceSignature = sourceSignature,
            InstalledVersion = installedVersion,
            Status = status,
            AvailableVersion = newest.File.Version,
            AvailableFileId = newest.File.Id,
            AvailableAt = newest.File.UpdatedAt ?? newest.File.CreatedAt,
            Changelog = BuildChangelog(
                installed,
                candidates,
                newest.Version,
                refreshed.AvailableVersions),
            UpdateUrl = refreshed.ModPageUrl,
            GameCompatibility = ModUpdateCompatibility.Compatible,
            LoaderCompatibility = loaderCompatibility,
            Diagnostic = diagnostic,
            LastAttemptAt = now,
            LastSuccessfulCheckAt = now
        };
    }

    private static ConnectRemoteFile? FindInstalledFile(
        ModConnectSource source,
        IReadOnlyList<ConnectRemoteFile> files,
        string installedVersion)
    {
        if (!string.IsNullOrWhiteSpace(source.DownloadedFileId))
        {
            var fileMatches = files.Where(file =>
                string.Equals(file.Id, source.DownloadedFileId, StringComparison.OrdinalIgnoreCase));
            var exactMatches = fileMatches.Take(2).ToArray();
            if (exactMatches.Length == 1)
                return exactMatches[0];
            if (exactMatches.Length > 1)
                return null;
        }

        if (source.Platform == ConnectPlatform.NexusMods)
            return null;

        var matches = files
            .Where(file => string.Equals(file.Version, installedVersion, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static bool? SameNexusVariant(ConnectRemoteFile installed, ConnectRemoteFile candidate)
    {
        var hasEvidence = false;
        if (!string.IsNullOrWhiteSpace(installed.GroupId)
            && !string.IsNullOrWhiteSpace(candidate.GroupId))
        {
            hasEvidence = true;
            if (!string.Equals(installed.GroupId, candidate.GroupId, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(installed.CategoryId)
            && !string.IsNullOrWhiteSpace(candidate.CategoryId))
        {
            hasEvidence = true;
            if (!string.Equals(installed.CategoryId, candidate.CategoryId, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        else if (!string.IsNullOrWhiteSpace(installed.Category)
                 && !string.IsNullOrWhiteSpace(candidate.Category))
        {
            hasEvidence = true;
            if (!string.Equals(installed.Category, candidate.Category, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (installed.IsPrimary.HasValue && candidate.IsPrimary.HasValue)
        {
            hasEvidence = true;
            if (installed.IsPrimary != candidate.IsPrimary)
                return false;
        }

        return hasEvidence ? true : null;
    }

    private static ModUpdateCompatibility GetFileCompatibility(
        ConnectPlatform platform,
        ConnectRemoteFile file)
    {
        if (platform != ConnectPlatform.ModIo || file.Platforms is not { Count: > 0 } platforms)
            return ModUpdateCompatibility.Compatible;

        var windows = platforms
            .Where(target => target.Platform.Equals("WINDOWS", StringComparison.OrdinalIgnoreCase)
                || target.Platform.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (windows.Any(target => target.Status == 1))
            return ModUpdateCompatibility.Compatible;
        if (windows.Any(target => target.Status is 0 or 3))
            return ModUpdateCompatibility.Unknown;
        if (windows.Any(target => target.Status == 2))
        {
            return ModUpdateCompatibility.Incompatible;
        }
        if (platforms.Any(target => target.Status is < 0 or > 3))
            return ModUpdateCompatibility.Unknown;
        var allPlatformsKnown = platforms.All(target =>
            target.Platform.Equals("ALL", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("WINDOWS", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("MAC", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("LINUX", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("ANDROID", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("IOS", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("XBOXONE", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("XBOXSERIESX", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("PLAYSTATION4", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("PLAYSTATION5", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("SWITCH", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("SWITCH2", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("OCULUS", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("SOURCE", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("WINDOWSSERVER", StringComparison.OrdinalIgnoreCase)
            || target.Platform.Equals("LINUXSERVER", StringComparison.OrdinalIgnoreCase));
        if (allPlatformsKnown && platforms.Any(target => target.Status == 1))
            return ModUpdateCompatibility.Incompatible;
        return ModUpdateCompatibility.Unknown;
    }

    private static ModUpdateCompatibility GetLoaderCompatibility(
        string? requiredLoader,
        IReadOnlyList<string> dependencies)
    {
        if (string.IsNullOrWhiteSpace(requiredLoader))
            return ModUpdateCompatibility.Compatible;

        var requiredKey = LoaderKey(requiredLoader);
        if (requiredKey is null)
            return ModUpdateCompatibility.Unknown;

        var declaredKeys = dependencies
            .Select(LoaderKey)
            .Where(key => key is not null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (declaredKeys.Contains(requiredKey, StringComparer.Ordinal))
            return ModUpdateCompatibility.Compatible;
        return declaredKeys.Length > 0
            ? ModUpdateCompatibility.Incompatible
            : ModUpdateCompatibility.Unknown;
    }

    private static string? LoaderKey(string value)
    {
        if (value.Contains("BepInEx", StringComparison.OrdinalIgnoreCase))
            return "bepinex";
        if (value.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase))
            return "melonloader";
        if (value.Contains("Godot", StringComparison.OrdinalIgnoreCase))
            return "godot";
        if (value.Contains("Unreal", StringComparison.OrdinalIgnoreCase)
            || value.Contains("UE", StringComparison.OrdinalIgnoreCase))
            return "unreal";
        if (value.Contains("Unity", StringComparison.OrdinalIgnoreCase))
            return "unity";
        return null;
    }

    private static ModUpdateNotification CreateNotification(
        Game game,
        Mod mod,
        ModConnectSource source,
        ModUpdateCheckResult result,
        DateTimeOffset now)
    {
        var idInput = string.Join(
            "\n",
            game.Id,
            mod.Id,
            source.Platform,
            result.SourceSignature,
            result.AvailableVersion);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idInput)));
        return new ModUpdateNotification
        {
            Id = id,
            GameId = game.Id,
            ModId = mod.Id,
            GameName = game.Name,
            ModName = string.IsNullOrWhiteSpace(source.Name) ? mod.Name : source.Name,
            Author = source.Author,
            Platform = source.Platform,
            SourceSignature = result.SourceSignature,
            InstalledVersion = result.InstalledVersion!,
            AvailableVersion = result.AvailableVersion!,
            AvailableFileId = result.AvailableFileId,
            AvailableAt = result.AvailableAt,
            Changelog = result.Changelog,
            UpdateUrl = result.UpdateUrl,
            Status = result.Status,
            GameCompatibility = result.GameCompatibility,
            LoaderCompatibility = result.LoaderCompatibility,
            Diagnostic = result.Diagnostic,
            FirstSeenAt = now,
            UpdatedAt = now
        };
    }

    private static string? BuildChangelog(
        UpdateVersion installed,
        IReadOnlyCollection<(ConnectRemoteFile File, UpdateVersion Version)> candidates,
        UpdateVersion available,
        IReadOnlyList<ConnectRemoteVersion> versions)
    {
        var sections = candidates
            .Where(candidate => candidate.Version.CompareTo(installed) > 0
                && candidate.Version.CompareTo(available) <= 0)
            .OrderBy(candidate => candidate.Version)
            .Select(candidate =>
            {
                var version = versions.FirstOrDefault(item =>
                    string.Equals(item.FileId, candidate.File.Id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.Version, candidate.File.Version, StringComparison.OrdinalIgnoreCase));
                var changelog = candidate.File.Changelog ?? version?.Changelog;
                return string.IsNullOrWhiteSpace(changelog)
                    ? null
                    : $"[{candidate.File.Version}]{Environment.NewLine}{changelog}";
            })
            .OfType<string>()
            .ToArray();
        return sections.Length == 0 ? null : string.Join(
            Environment.NewLine + Environment.NewLine,
            sections);
    }

    private static ModUpdateCheckResult CreateFailed(
        ModUpdateCheckResult? previous,
        Guid gameId,
        Guid modId,
        string sourceSignature,
        string? installedVersion,
        ConnectPlatformLookupResult lookup,
        DateTimeOffset now)
    {
        var canKeepPrevious = previous is not null
            && previous.SourceSignature == sourceSignature
            && string.Equals(previous.InstalledVersion, installedVersion, StringComparison.Ordinal);
        return new ModUpdateCheckResult
        {
            GameId = gameId,
            ModId = modId,
            SourceSignature = sourceSignature,
            InstalledVersion = installedVersion,
            Status = ModUpdateStatus.CheckFailed,
            AvailableVersion = canKeepPrevious ? previous!.AvailableVersion : null,
            AvailableFileId = canKeepPrevious ? previous!.AvailableFileId : null,
            AvailableAt = canKeepPrevious ? previous!.AvailableAt : null,
            Changelog = canKeepPrevious ? previous!.Changelog : null,
            UpdateUrl = canKeepPrevious ? previous!.UpdateUrl : null,
            GameCompatibility = canKeepPrevious
                ? previous!.GameCompatibility
                : ModUpdateCompatibility.Unknown,
            LoaderCompatibility = canKeepPrevious
                ? previous!.LoaderCompatibility
                : ModUpdateCompatibility.Unknown,
            Diagnostic = lookup.Diagnostic ?? $"Weryfikacja CONNECT nie powiodła się: {lookup.Status}.",
            LastAttemptAt = now,
            LastSuccessfulCheckAt = canKeepPrevious ? previous!.LastSuccessfulCheckAt : null
        };
    }

    private static ModUpdateCheckResult CreateUnknown(
        Guid gameId,
        Guid modId,
        string sourceSignature,
        string? installedVersion,
        string diagnostic,
        DateTimeOffset now,
        DateTimeOffset? lastSuccessfulCheckAt) =>
        CreateResult(
            gameId,
            modId,
            sourceSignature,
            installedVersion,
            ModUpdateStatus.Unknown,
            diagnostic,
            now,
            lastSuccessfulCheckAt);

    private static ModUpdateCheckResult CreateResult(
        Guid gameId,
        Guid modId,
        string sourceSignature,
        string? installedVersion,
        ModUpdateStatus status,
        string diagnostic,
        DateTimeOffset now,
        DateTimeOffset? lastSuccessfulCheckAt,
        string? availableVersion = null,
        ModUpdateCompatibility gameCompatibility = ModUpdateCompatibility.Unknown,
        ModUpdateCompatibility loaderCompatibility = ModUpdateCompatibility.Unknown) =>
        new()
        {
            GameId = gameId,
            ModId = modId,
            SourceSignature = sourceSignature,
            InstalledVersion = installedVersion,
            Status = status,
            AvailableVersion = availableVersion,
            GameCompatibility = gameCompatibility,
            LoaderCompatibility = loaderCompatibility,
            Diagnostic = diagnostic,
            LastAttemptAt = now,
            LastSuccessfulCheckAt = lastSuccessfulCheckAt
        };

    private static string? GetInstalledVersion(Mod mod, ModConnectSource? source) =>
        mod.Version ?? mod.Identity?.Version ?? source?.InstalledVersion;

    private static string CreateSourceSignature(ModConnectSource? source)
    {
        var value = source is null
            ? "no-source"
            : string.Join(
                "\n",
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
        expected.Platform == actual.Platform
        && expected.GameId == actual.GameId
        && expected.ModId == actual.ModId
        && SamePlatformGameId(expected, actual)
        && string.Equals(expected.PlatformModId, actual.PlatformModId, StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrWhiteSpace(expected.PackageId)
            || string.Equals(expected.PackageId, actual.PackageId, StringComparison.OrdinalIgnoreCase));

    private static bool SamePlatformGameId(ModConnectSource expected, ModConnectSource actual) =>
        string.Equals(expected.PlatformGameId, actual.PlatformGameId, StringComparison.OrdinalIgnoreCase)
        || expected.Platform == ConnectPlatform.NexusMods
        && !string.IsNullOrWhiteSpace(expected.PlatformGameId)
        && !long.TryParse(expected.PlatformGameId, out _)
        && Uri.TryCreate(actual.ModPageUrl, UriKind.Absolute, out var page)
        && (page.Host.Equals("nexusmods.com", StringComparison.OrdinalIgnoreCase)
            || page.Host.EndsWith(".nexusmods.com", StringComparison.OrdinalIgnoreCase))
        && page.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() is { } domain
        && string.Equals(domain, expected.PlatformGameId, StringComparison.OrdinalIgnoreCase);

    private sealed class UpdateVersion : IComparable<UpdateVersion>
    {
        private readonly BigInteger[] _parts;
        private readonly string[] _prerelease;

        private UpdateVersion(BigInteger[] parts, string[] prerelease)
        {
            _parts = parts;
            _prerelease = prerelease;
        }

        public bool IsPrerelease => _prerelease.Length > 0;

        public static bool TryParse(string value, out UpdateVersion version)
        {
            version = null!;
            var normalized = value.Trim();
            if (normalized.StartsWith('v') || normalized.StartsWith('V'))
                normalized = normalized[1..];

            var buildIndex = normalized.IndexOf('+');
            if (buildIndex >= 0)
                normalized = normalized[..buildIndex];
            var prereleaseIndex = normalized.IndexOf('-');
            var core = prereleaseIndex >= 0 ? normalized[..prereleaseIndex] : normalized;
            var prerelease = prereleaseIndex >= 0
                ? normalized[(prereleaseIndex + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries)
                : [];
            var pieces = core.Split('.');
            if (pieces.Length is < 1 or > 4
                || pieces.Any(piece => !BigInteger.TryParse(
                    piece,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out _)))
            {
                return false;
            }

            if (prereleaseIndex >= 0
                && (prerelease.Length == 0
                    || prerelease.Any(part => part.Any(character =>
                        !char.IsAsciiLetterOrDigit(character) && character != '-'))))
            {
                return false;
            }

            var parts = pieces.Select(piece => BigInteger.Parse(
                piece,
                NumberStyles.None,
                CultureInfo.InvariantCulture)).ToArray();
            version = new UpdateVersion(parts, prerelease);
            return true;
        }

        public int CompareTo(UpdateVersion? other)
        {
            if (other is null)
                return 1;
            for (var index = 0; index < Math.Max(_parts.Length, other._parts.Length); index++)
            {
                var first = index < _parts.Length ? _parts[index] : BigInteger.Zero;
                var second = index < other._parts.Length ? other._parts[index] : BigInteger.Zero;
                var comparison = first.CompareTo(second);
                if (comparison != 0)
                    return comparison;
            }

            if (!IsPrerelease && !other.IsPrerelease)
                return 0;
            if (!IsPrerelease)
                return 1;
            if (!other.IsPrerelease)
                return -1;

            for (var index = 0; index < Math.Max(_prerelease.Length, other._prerelease.Length); index++)
            {
                if (index >= _prerelease.Length)
                    return -1;
                if (index >= other._prerelease.Length)
                    return 1;
                var first = _prerelease[index];
                var second = other._prerelease[index];
                var firstNumeric = BigInteger.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var firstNumber);
                var secondNumeric = BigInteger.TryParse(second, NumberStyles.None, CultureInfo.InvariantCulture, out var secondNumber);
                var comparison = firstNumeric && secondNumeric
                    ? firstNumber.CompareTo(secondNumber)
                    : firstNumeric != secondNumeric
                        ? firstNumeric ? -1 : 1
                        : string.Compare(first, second, StringComparison.OrdinalIgnoreCase);
                if (comparison != 0)
                    return comparison;
            }
            return 0;
        }
    }
}
