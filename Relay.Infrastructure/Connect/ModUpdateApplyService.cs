using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Connect;

public sealed class ModUpdateApplyService(
    IGameRepository games,
    IModRepository mods,
    IModConnectSourceRepository sources,
    IConnectService connect,
    IModUpdateDownloadService downloads,
    IModUpdateDetectionService updateDetection,
    IModLibraryService library,
    IModWarehouseService warehouse,
    IGameOperationState gameOperations,
    IRunningGameDetector runningGames,
    ISafeScanService safeScan,
    IModDependencyCheckService dependencyChecks,
    IModConflictCheckService conflictChecks,
    IModShieldResults? modShieldResults = null,
    IModUpdateTransactionRepository? updateTransactions = null,
    IAppDataPaths? appDataPaths = null,
    IModConfigurationService? configurations = null,
    IBagService? bags = null,
    IModLoadOrderService? loadOrders = null,
    IRelayShieldService? relayShield = null,
    IDiagnosticsService? diagnostics = null,
    IOperationLogger? logger = null) : IModUpdateApplyService
{
    private sealed record UpdateBackupFile(string RelativePath, string Sha256, long Size);
    private sealed record PreviousVersionShieldResults(
        RelayShieldScanResult Archive,
        RelayShieldScanResult? Work);

    public async Task<ModUpdateApplyResult> ApplyAsync(
        ModUpdateNotification update,
        string? manuallySelectedArchivePath = null,
        IProgress<ModUpdateApplyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        using var apiMeasurement = ConnectApiClient.BeginRequestMeasurement();
        return await DiagnosticsPerformanceTracker.MeasureAsync(
            diagnostics,
            logger,
            "UPDATE CENTER",
            "Apply",
            null,
            () => ApplyCoreAsync(update, manuallySelectedArchivePath, progress, cancellationToken),
            cancellationToken,
            gameIdOverride: update.GameId,
            gameNameOverride: update.GameName,
            apiRequestCountProvider: () => apiMeasurement.RequestCount);
    }

    private async Task<ModUpdateApplyResult> ApplyCoreAsync(
        ModUpdateNotification update,
        string? manuallySelectedArchivePath,
        IProgress<ModUpdateApplyProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        Report(progress, update, ModUpdateApplyPhase.Preflight, "Sprawdzanie źródła i stanu gry.");
        if (update.Status != ModUpdateStatus.UpdateAvailable
            || string.IsNullOrWhiteSpace(update.AvailableFileId)
            || string.IsNullOrWhiteSpace(update.AvailableVersion))
        {
            return Failure(update, "Powiadomienie nie wskazuje jednoznacznego pliku i wersji aktualizacji.");
        }

        var currentNotifications = await updateDetection.GetActiveNotificationsAsync(cancellationToken);
        if (!currentNotifications.Any(candidate =>
                candidate.Id == update.Id
                && candidate.GameId == update.GameId
                && candidate.ModId == update.ModId
                && candidate.SourceSignature == update.SourceSignature
                && candidate.Status == ModUpdateStatus.UpdateAvailable
                && candidate.AvailableFileId == update.AvailableFileId
                && candidate.AvailableVersion == update.AvailableVersion))
        {
            return Failure(update, "Aktualizacja zmieniła się od czasu wyświetlenia powiadomienia. Uruchom ponowne CHECK.");
        }

        IDisposable? operation = null;
        if (!gameOperations.TryBeginOperation(update.GameId, out operation))
            return Failure(update, "Inna operacja dla tej gry jest już w toku.");
        using (operation)
        {
            var game = (await games.GetAllAsync(cancellationToken))
                .FirstOrDefault(candidate => candidate.Id == update.GameId);
            var mod = (await mods.GetByGameAsync(update.GameId, cancellationToken))
                .FirstOrDefault(candidate => candidate.Id == update.ModId);
            var source = await sources.GetAsync(update.GameId, update.ModId, cancellationToken);
            if (game is null || mod is null || source is null
                || source.GameId != update.GameId
                || source.ModId != update.ModId
                || source.Platform != update.Platform
                || source.Status is not (ConnectSourceStatus.Confirmed or ConnectSourceStatus.Manual)
                || !library.IsIdentityCurrent(mod))
            {
                return Failure(update, "Nie można potwierdzić bieżącej tożsamości moda, gry lub źródła.");
            }
            if (ModLibraryService.IsManagedLoaderMod(mod))
                return Failure(update, "Aktualizacja zarządzanego loadera wymaga osobnego, zatwierdzonego przepływu.");
            if (!mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                && !mod.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase))
            {
                return Failure(update, $"Nie można bezpiecznie aktualizować moda w stanie „{mod.Status}”.");
            }

            if (await runningGames.IsRunningAsync(game, cancellationToken))
                return Failure(update, "Zamknij grę przed rozpoczęciem aktualizacji moda.");
            if (await safeScan.HasPendingRecoveryAsync(game.Id, cancellationToken))
                return Failure(update, "Najpierw wyjaśnij odzyskiwanie Safe Scan dla tej gry.");
            if (updateTransactions is null || appDataPaths is null || configurations is null
                || bags is null || loadOrders is null)
            {
                return Failure(update, "Nie wszystkie mechanizmy ochrony aktualizacji są dostępne.");
            }

            var refreshed = await updateDetection.CheckModAsync(
                update.GameId,
                update.ModId,
                force: true,
                cancellationToken);
            if (refreshed.Status != ModUpdateStatus.UpdateAvailable
                || refreshed.AvailableFileId != update.AvailableFileId
                || !string.Equals(
                    refreshed.AvailableVersion,
                    update.AvailableVersion,
                    StringComparison.OrdinalIgnoreCase)
                || refreshed.GameCompatibility == ModUpdateCompatibility.Incompatible
                || refreshed.LoaderCompatibility == ModUpdateCompatibility.Incompatible)
            {
                return Failure(update,
                    refreshed.Diagnostic
                    ?? "Platforma nie potwierdziła zgodności i aktualności wybranej wersji.");
            }

            source = await sources.GetAsync(update.GameId, update.ModId, cancellationToken)
                ?? throw new InvalidDataException("Źródło CONNECT zniknęło podczas weryfikacji aktualizacji.");
            if (source.Platform != update.Platform
                || source.Status is not (ConnectSourceStatus.Confirmed or ConnectSourceStatus.Manual))
            {
                return Failure(update, "Źródło CONNECT zmieniło się podczas weryfikacji aktualizacji.");
            }

            var wasActive = mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase);
            var oldMods = await mods.GetByGameAsync(game.Id, cancellationToken);
            var oldDeployment = await library.VerifyDeploymentStateAsync(game, oldMods, cancellationToken);
            if (wasActive && oldDeployment.Issues.Any(issue =>
                    issue.GameId == game.Id && issue.ModId == mod.Id))
            {
                return Failure(update, "Dotychczasowe wdrożenie nie jest zweryfikowane; aktualizacja została wstrzymana.");
            }

            var temporaryDirectory = Path.Combine(
                Path.GetTempPath(),
                "Relay",
                "UpdateStage",
                Guid.NewGuid().ToString("N"));
            string? downloadedPath = null;
            string? oldWorkBackupPath = null;
            string? oldWorkSha256 = null;
            string? activeWorkPath = null;
            string? stagedWorkDirectory = null;
            string? stagedWorkSha256 = null;
            var oldWorkMoved = false;
            var newWorkMoved = false;
            var withdrawalAttempted = false;
            var oldSourceUpdated = false;
            var oldModPersistedAsNew = false;
            var newVersionInstalled = false;
            var transactionCompleted = false;
            var shieldStatus = ModUpdateShieldStatus.Waiting;
            ModImportResult? installResult = null;
            ModConflictCheckRecord? conflictsBefore = null;
            IReadOnlyList<ModDependencyCheckRecord>? dependenciesBefore = null;
            ModLoadOrderRecord? oldLoadOrder = null;
            ModUpdateTransaction? updateTransaction = null;
            var updateWarnings = new List<string>();
            try
            {
                conflictsBefore = await conflictChecks.CheckAsync(game, oldMods, cancellationToken);
                dependenciesBefore = await dependencyChecks.EvaluateAsync(
                    game,
                    oldMods,
                    oldDeployment,
                    cancellationToken: cancellationToken);
                oldLoadOrder = await loadOrders.EvaluatePlannedAsync(game, oldMods, cancellationToken);
                var existingArchiveIssues = await warehouse.VerifyArchivesAsync(game, [mod], cancellationToken);
                if (existingArchiveIssues.Count > 0)
                    throw new InvalidOperationException(
                        "Nie można potwierdzić trwałej kopii poprzedniej wersji: "
                        + string.Join(" ", existingArchiveIssues.Select(issue => issue.Description)));
                var configurationSnapshot = await configurations.SaveWithinOperationAsync(game.Id, cancellationToken);
                var bagSnapshots = await bags.GetByGameAsync(game.Id, cancellationToken);

                if (manuallySelectedArchivePath is null)
                {
                    Directory.CreateDirectory(temporaryDirectory);
                    var extension = GetArchiveExtension(source, update.AvailableFileId, mod.ArchivePath);
                    downloadedPath = Path.Combine(temporaryDirectory, "update" + extension);
                    Report(progress, update, ModUpdateApplyPhase.Downloading,
                        "Pobieranie wskazanej wersji z oficjalnej platformy.");
                    var downloadProgress = new Progress<ConnectDownloadProgress>(item =>
                    {
                        var percent = item.TotalBytes is > 0
                            ? Math.Clamp(item.BytesReceived * 100d / item.TotalBytes.Value, 0d, 100d)
                            : (double?)null;
                        Report(progress, update, ModUpdateApplyPhase.Downloading,
                            item.TotalBytes is > 0
                                ? $"Pobieranie aktualizacji: {item.BytesReceived:N0} / {item.TotalBytes.Value:N0} bajtów."
                                : $"Pobrano {item.BytesReceived:N0} bajtów aktualizacji.",
                            percent,
                            shieldStatus);
                    });
                    var download = await downloads.DownloadAsync(
                        source,
                        update.AvailableFileId,
                        update.AvailableVersion,
                        downloadedPath,
                        downloadProgress,
                        cancellationToken);
                    if (download.Status != ConnectPlatformOperationStatus.Succeeded)
                    {
                        var pageUrl = ValidateOfficialPage(source);
                        var requiresManual = download.Status is ConnectPlatformOperationStatus.AccessDenied
                            or ConnectPlatformOperationStatus.AuthenticationRequired
                            or ConnectPlatformOperationStatus.RateLimited
                            or ConnectPlatformOperationStatus.ConnectionFailed
                            or ConnectPlatformOperationStatus.Offline;
                        return new ModUpdateApplyResult
                        {
                            Succeeded = false,
                            GameId = update.GameId,
                            ModId = update.ModId,
                            Message = download.Diagnostic ?? "Nie udało się pobrać aktualizacji.",
                            RequiresManualDownload = requiresManual && pageUrl is not null,
                            OfficialPageUrl = requiresManual ? pageUrl : null
                        };
                    }
                }
                else
                {
                    if (!File.Exists(manuallySelectedArchivePath))
                        return Failure(update, "Wskazane archiwum aktualizacji nie istnieje.");
                    downloadedPath = Path.GetFullPath(manuallySelectedArchivePath);
                }

                shieldStatus = ModUpdateShieldStatus.Verifying;
                Report(progress, update, ModUpdateApplyPhase.Shield,
                    "R SHIELD skanuje pobrane archiwum i jego zawartość.",
                    shieldStatus: shieldStatus);
                var prepared = await library.PrepareUpdateArchiveAsync(
                    game,
                    mod,
                    downloadedPath,
                    cancellationToken);
                stagedWorkDirectory = prepared.StagedWorkDirectory;
                if (prepared.Identity is null
                    || (prepared.Identity.Version is { Length: > 0 } archiveVersion
                        && !archiveVersion.Equals(update.AvailableVersion, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidDataException(
                        "Metadane archiwum nie potwierdzają wersji wskazanej przez platformę.");
                }
                if (!IsConfirmedClean(prepared.ArchiveScan)
                    || !IsConfirmedClean(prepared.ExtractedScan))
                {
                    shieldStatus = prepared.ArchiveScan?.DetectedThreats.Count > 0
                        || prepared.ExtractedScan?.DetectedThreats.Count > 0
                            ? ModUpdateShieldStatus.ThreatDetected
                            : ModUpdateShieldStatus.Failed;
                    throw new InvalidOperationException(
                        "R SHIELD nie potwierdził czystego wyniku dla nowej wersji moda.");
                }
                if (stagedWorkDirectory is null)
                    throw new InvalidDataException("Brakuje przygotowanego katalogu roboczego aktualizacji.");
                await VerifyPreparedWorkAsync(prepared, stagedWorkDirectory, cancellationToken);
                stagedWorkSha256 = await CalculateWorkFingerprintAsync(
                    stagedWorkDirectory, cancellationToken);
                using var storedArchiveLease = await PinVerifiedUpdateArchiveAsync(prepared, cancellationToken);
                shieldStatus = ModUpdateShieldStatus.Verified;

                if (manuallySelectedArchivePath is not null
                    && !await MatchesSelectedSourceAsync(
                        game,
                        mod,
                        source,
                        update,
                        prepared,
                        cancellationToken))
                {
                    throw new InvalidDataException(
                        "Wybrane archiwum nie odpowiada dokładnemu modowi, plikowi i wersji w CONNECT.");
                }

                var updatedMod = mod with
                {
                    Version = update.AvailableVersion,
                    ArchivePath = prepared.ArchivePath,
                    ArchiveSize = prepared.ArchiveSize,
                    Format = prepared.Format,
                    ModType = prepared.ModType,
                    Identity = prepared.Identity,
                    Status = "WYŁĄCZONY",
                    CopiedFilesJson = null,
                    DeploymentFilesJson = null,
                    DeploymentMethod = "Nieznana",
                    ErrorMessage = null
                };
                var plannedMods = oldMods
                    .Select(candidate => candidate.Id == mod.Id ? updatedMod with { Status = mod.Status } : candidate)
                    .ToArray();
                var staleIdentityIds = new HashSet<Guid>();
                var verifiedIdentityIds = new HashSet<Guid>();
                var reportedUncertainIdentityIds = new HashSet<Guid>();
                async Task VerifyConflictIdentitiesAsync(IReadOnlyList<ModDependencyCheckRecord> records)
                {
                    var candidates = records.SelectMany(record => record.Results)
                        .Where(result => result.Kind == ModDependencyKind.Incompatible
                            && result.Status == ModDependencyCheckStatus.Conflict
                            && result.Confidence == ModIdentityConfidence.Confirmed
                            && result.TargetModId.HasValue)
                        .SelectMany(result => new[] { result.DeclaringModId, result.TargetModId!.Value })
                        .ToHashSet();
                    foreach (var candidate in oldMods.Where(candidate => candidates.Contains(candidate.Id)))
                    {
                        if (!staleIdentityIds.Contains(candidate.Id)
                            && !verifiedIdentityIds.Contains(candidate.Id))
                        {
                            if (await ModIdentityAnalyzer.IsContentCurrentAsync(candidate, cancellationToken))
                                verifiedIdentityIds.Add(candidate.Id);
                            else
                                staleIdentityIds.Add(candidate.Id);
                        }
                        if (staleIdentityIds.Contains(candidate.Id)
                            && reportedUncertainIdentityIds.Add(candidate.Id))
                        {
                            updateWarnings.Add(
                                $"Nie potwierdzono aktualnej zawartości tożsamości moda „{candidate.Name}”; deklarowana niekompatybilność pozostaje niepewna.");
                        }
                    }
                }
                var uncertainCurrentIds = staleIdentityIds.ToHashSet();
                foreach (var issue in oldDeployment.Issues.Where(issue => issue.GameId == game.Id))
                {
                    if (issue.ModId is Guid issueModId)
                        uncertainCurrentIds.Add(issueModId);
                    else
                        uncertainCurrentIds.UnionWith(oldMods.Select(candidate => candidate.Id));
                }
                var baselinePlannedDependencies = await dependencyChecks.EvaluatePlannedAsync(
                    game, oldMods, oldMods, cancellationToken: cancellationToken);
                var plannedDependencies = await dependencyChecks.EvaluatePlannedAsync(
                    game,
                    oldMods,
                    plannedMods,
                    cancellationToken: cancellationToken);
                await VerifyConflictIdentitiesAsync(plannedDependencies);
                uncertainCurrentIds.UnionWith(staleIdentityIds);
                if (HasNewRequiredDependencyFailure(dependenciesBefore, plannedDependencies))
                    throw new InvalidOperationException(
                        "Planowany stan powoduje nową, potwierdzoną zależność wymaganą, której CHECK nie może spełnić.");
                if (HasNewConfirmedDeclaredConflict(
                        baselinePlannedDependencies, plannedDependencies, plannedMods, uncertainCurrentIds))
                    throw new InvalidOperationException(
                        "Nowa wersja deklaruje nową, potwierdzoną niekompatybilność aktywnych modów.");

                var plannedLoadOrder = await loadOrders.EvaluatePlannedAsync(game, plannedMods, cancellationToken);
                if (HasNewBlockingLoadOrderProblem(oldLoadOrder, plannedLoadOrder))
                    throw new InvalidOperationException(
                        "SORT wykrył nowy, potwierdzony problem cyklu, sprzecznej lub nieprawidłowej kolejności.");
                updateWarnings.AddRange(GetNewLoadOrderWarnings(oldLoadOrder, plannedLoadOrder));
                updateWarnings.AddRange(GetDependencyWarnings(dependenciesBefore, plannedDependencies));
                var relevantFileModIds = plannedMods
                    .Where(candidate => candidate.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    .Select(candidate => candidate.Id)
                    .ToHashSet();
                foreach (var bag in bagSnapshots.Where(candidate =>
                             candidate.Mods.Any(entry => entry.ModId == mod.Id && entry.IsActive)))
                {
                    relevantFileModIds.UnionWith(bag.Mods.Where(entry => entry.IsActive).Select(entry => entry.ModId));
                }
                var stagedFileConflicts = await StagedFileConflictCheck.EvaluateAsync(
                    appDataPaths, game, mod, updatedMod, stagedWorkDirectory,
                    oldMods.Where(candidate => relevantFileModIds.Contains(candidate.Id)).ToArray(),
                    cancellationToken);
                var stagedResourceEdges = await StagedResourceConflictCheck.EvaluateAsync(
                    appDataPaths, game, oldMods, updatedMod, cancellationToken);
                await StagedFileConflictCheck.RevalidateDeploymentsAsync(
                    appDataPaths, game, oldMods, stagedFileConflicts, cancellationToken);
                verifiedIdentityIds.UnionWith(stagedFileConflicts.VerifiedModIds);
                updateWarnings.AddRange(stagedFileConflicts.Warnings);
                updateWarnings.AddRange(StagedResourceConflictCheck.WarningsForActiveMods(
                    mod.Id, plannedMods, stagedResourceEdges));
                if (stagedFileConflicts.ForActiveMods(mod.Id, plannedMods, uncertainCurrentIds).Count > 0)
                    throw new InvalidOperationException(
                        "Nowa wersja powoduje nowy, potwierdzony konflikt plików aktywnych modów.");
                if (stagedFileConflicts.ForActiveMods(mod.Id, plannedMods, staleIdentityIds).Count
                    > stagedFileConflicts.ForActiveMods(mod.Id, plannedMods, uncertainCurrentIds).Count)
                    updateWarnings.Add("Stan wdrożenia nie pozwala potwierdzić konfliktu plików nowej wersji.");
                updateWarnings.Add(
                    "WALKI przed aktualizacją nie analizuje wszystkich zasobów przygotowanej nowej wersji; nowe konflikty mogą pozostać niewykryte przed wdrożeniem.");
                updateWarnings.AddRange(GetConflictWarnings(
                    conflictsBefore,
                    await conflictChecks.CheckCurrentContentWithoutPersistingAsync(
                        game, plannedMods, cancellationToken)));

                foreach (var bag in bagSnapshots.Where(candidate =>
                             candidate.Mods.Any(entry => entry.ModId == mod.Id)))
                {
                    var desiredById = bag.Mods.ToDictionary(entry => entry.ModId, entry => entry.IsActive);
                    var bagBefore = oldMods.Select(candidate => candidate with
                    {
                        Status = desiredById.TryGetValue(candidate.Id, out var active) && active
                            ? "AKTYWNY"
                            : "WYŁĄCZONY"
                    }).ToArray();
                    var bagAfter = bagBefore.Select(candidate =>
                        candidate.Id == updatedMod.Id
                            ? updatedMod with { Status = candidate.Status }
                            : candidate).ToArray();
                    updateWarnings.AddRange(StagedResourceConflictCheck.WarningsForActiveMods(
                            mod.Id, bagAfter, stagedResourceEdges)
                        .Select(warning => $"BAG „{bag.Name}”: {warning}"));
                    if (stagedFileConflicts.ForActiveMods(mod.Id, bagAfter, uncertainCurrentIds).Count > 0)
                        throw new InvalidOperationException(
                            $"Aktualizacja powoduje nowy, potwierdzony konflikt plików w BAG-u „{bag.Name}”.");
                    if (stagedFileConflicts.ForActiveMods(mod.Id, bagAfter, staleIdentityIds).Count
                        > stagedFileConflicts.ForActiveMods(mod.Id, bagAfter, uncertainCurrentIds).Count)
                        updateWarnings.Add($"BAG „{bag.Name}”: stan wdrożenia nie pozwala potwierdzić konfliktu plików.");
                    var bagDependenciesBefore = await dependencyChecks.EvaluatePlannedAsync(
                        game, oldMods, bagBefore, cancellationToken: cancellationToken);
                    var bagDependenciesAfter = await dependencyChecks.EvaluatePlannedAsync(
                        game, oldMods, bagAfter, cancellationToken: cancellationToken);
                    await VerifyConflictIdentitiesAsync(bagDependenciesAfter);
                    EnsureMatchingDependencySnapshots(baselinePlannedDependencies, bagDependenciesBefore);
                    if (HasNewRequiredDependencyFailure(bagDependenciesBefore, bagDependenciesAfter))
                        throw new InvalidOperationException(
                            $"Aktualizacja powoduje potwierdzony problem wymaganych zależności w BAG-u „{bag.Name}”.");
                    if (HasNewConfirmedDeclaredConflict(
                            bagDependenciesBefore, bagDependenciesAfter, bagAfter, staleIdentityIds))
                        throw new InvalidOperationException(
                            $"Aktualizacja powoduje nową, potwierdzoną niekompatybilność w BAG-u „{bag.Name}”.");

                    var bagConflictsBefore = await conflictChecks.CheckCurrentContentWithoutPersistingAsync(
                        game, bagBefore, cancellationToken);
                    var bagConflictsAfter = await conflictChecks.CheckCurrentContentWithoutPersistingAsync(
                        game, bagAfter, cancellationToken);
                    if (HasNewConfirmedConflict(bagConflictsBefore, bagConflictsAfter))
                        throw new InvalidOperationException(
                            $"Aktualizacja powoduje nowy potwierdzony konflikt w BAG-u „{bag.Name}”.");
                    updateWarnings.AddRange(GetDependencyWarnings(bagDependenciesBefore, bagDependenciesAfter)
                        .Select(warning => $"BAG „{bag.Name}”: {warning}"));
                    updateWarnings.AddRange(GetConflictWarnings(bagConflictsBefore, bagConflictsAfter)
                        .Select(warning => $"BAG „{bag.Name}”: {warning}"));

                    var bagBeforeOrder = await loadOrders.EvaluatePlannedAsync(game, bagBefore, cancellationToken);
                    var bagAfterOrder = await loadOrders.EvaluatePlannedAsync(game, bagAfter, cancellationToken);
                    if (HasNewBlockingLoadOrderProblem(bagBeforeOrder, bagAfterOrder))
                        throw new InvalidOperationException(
                            $"Aktualizacja powoduje potwierdzony problem SORT w BAG-u „{bag.Name}”.");
                    updateWarnings.AddRange(GetNewLoadOrderWarnings(bagBeforeOrder, bagAfterOrder)
                        .Select(warning => $"BAG „{bag.Name}”: {warning}"));
                    updateWarnings.Add(
                        $"BAG „{bag.Name}” zawiera tę wersję moda. Zapis BAG-a pozostaje bez zmian i wymaga ponownego przeglądu przed aktywacją.");
                }

                if (updateWarnings.Count > 0)
                {
                    Report(progress, update, ModUpdateApplyPhase.Preflight,
                        "Ostrzeżenia: " + string.Join(" ", updateWarnings.Distinct(StringComparer.Ordinal)));
                }

                Report(progress, update, ModUpdateApplyPhase.Backup,
                    "Tworzenie punktu powrotu i wycofywanie poprzedniej wersji.",
                    shieldStatus: shieldStatus);
                shieldStatus = ModUpdateShieldStatus.Verifying;
                await VerifyPreparedWorkAsync(prepared, stagedWorkDirectory, cancellationToken);
                var preMutationDependencies = await dependencyChecks.EvaluatePlannedAsync(
                    game, oldMods, oldMods, cancellationToken: cancellationToken);
                EnsureMatchingDependencySnapshots(baselinePlannedDependencies, preMutationDependencies);
                foreach (var candidate in oldMods.Where(candidate => verifiedIdentityIds.Contains(candidate.Id)))
                {
                    if (!await ModIdentityAnalyzer.IsContentCurrentAsync(candidate, cancellationToken))
                    {
                        throw new InvalidOperationException(
                            $"Zawartość tożsamości moda „{candidate.Name}” zmieniła się podczas preflight.");
                    }
                }
                await StagedFileConflictCheck.RevalidateDeploymentsAsync(
                    appDataPaths, game, oldMods, stagedFileConflicts, cancellationToken);
                shieldStatus = ModUpdateShieldStatus.Verified;
                updateTransaction = await CreateUpdateTransactionAsync(
                    game,
                    mod,
                    source,
                    configurationSnapshot,
                    bagSnapshots,
                    dependenciesBefore,
                    conflictsBefore,
                    oldLoadOrder,
                    cancellationToken);
                await SaveTransactionStateAsync(
                    updateTransaction,
                    ModUpdateTransactionState.Mutating,
                    null,
                    cancellationToken);
                if (wasActive)
                {
                    withdrawalAttempted = true;
                    var withdrawn = await library.DisableAsync(mod, cancellationToken);
                    if (!withdrawn.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase)
                        || !string.IsNullOrWhiteSpace(withdrawn.ErrorMessage))
                    {
                        throw new InvalidOperationException(
                            withdrawn.ErrorMessage ?? "Nie udało się bezpiecznie wycofać poprzedniej wersji.");
                    }
                    await SaveTransactionStateAsync(
                        updateTransaction,
                        ModUpdateTransactionState.Mutating,
                        "Poprzednie wdrożenie zostało wycofane.",
                        cancellationToken);
                }

                var canonicalWorkDirectory = ModLibraryService.GetWorkDirectory(prepared.ArchivePath, false);
                activeWorkPath = canonicalWorkDirectory;
                stagedWorkDirectory ??= canonicalWorkDirectory;
                ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, stagedWorkDirectory);
                ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, canonicalWorkDirectory);
                if (!PathEquals(stagedWorkDirectory, canonicalWorkDirectory))
                {
                    if (Directory.Exists(canonicalWorkDirectory))
                    {
                        if (updateTransaction.WorkManifestPath is null)
                            throw new InvalidDataException("Brakuje manifestu poprzedniego katalogu roboczego.");
                        await VerifyDirectorySnapshotAsync(
                            canonicalWorkDirectory, updateTransaction.WorkManifestPath, cancellationToken);
                        oldWorkSha256 = await CalculateWorkFingerprintAsync(canonicalWorkDirectory, cancellationToken);
                        oldWorkBackupPath = canonicalWorkDirectory + ".update-rollback-" + Guid.NewGuid().ToString("N");
                        Directory.Move(canonicalWorkDirectory, oldWorkBackupPath);
                        oldWorkMoved = true;
                    }
                    Directory.Move(stagedWorkDirectory, canonicalWorkDirectory);
                    newWorkMoved = true;
                }

                await mods.UpsertAsync(updatedMod, cancellationToken);
                oldModPersistedAsNew = true;
                await SaveTransactionStateAsync(
                    updateTransaction,
                    ModUpdateTransactionState.Mutating,
                    "Zapisano metadane nowej wersji.",
                    cancellationToken);
                if (wasActive)
                {
                    Report(progress, update, ModUpdateApplyPhase.Installing,
                        "Instalowanie nowej wersji przez transakcję deployment Relay.",
                        shieldStatus: shieldStatus);
                    shieldStatus = ModUpdateShieldStatus.Verifying;
                    await VerifyPreparedWorkAsync(prepared, canonicalWorkDirectory, cancellationToken);
                    StagedFileConflictCheck.RevalidateUnrealTarget(game, stagedFileConflicts);
                    shieldStatus = ModUpdateShieldStatus.Verified;
                    installResult = await library.InstallAsync(
                        updatedMod,
                        game.InstallPath,
                        targetDirectory: stagedFileConflicts.UnrealTargetDirectory,
                        cancellationToken: cancellationToken);
                    if (!installResult.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            installResult.ErrorMessage ?? "Instalacja nowej wersji nie została ukończona.");
                    }
                    updatedMod = WithInstallResult(updatedMod, installResult);
                    await mods.UpsertAsync(updatedMod, cancellationToken);
                    newVersionInstalled = true;
                }
                else
                {
                    await mods.UpsertAsync(updatedMod, cancellationToken);
                }

                Report(progress, update, ModUpdateApplyPhase.Verifying,
                    "Weryfikacja wdrożenia, zależności i konfliktów nowej wersji.",
                    shieldStatus: shieldStatus);
                var currentMods = await mods.GetByGameAsync(game.Id, cancellationToken);
                var deployment = await library.VerifyDeploymentStateAsync(game, currentMods, cancellationToken);
                var newDeploymentIssues = deployment.Issues.Where(issue =>
                    issue.GameId == game.Id
                    && (issue.ModId == mod.Id || issue.ModId is null && wasActive)
                    && !oldDeployment.Issues.Any(previous => previous.Key == issue.Key));
                if (newDeploymentIssues.Any())
                    throw new InvalidOperationException(
                        "Końcowa weryfikacja wdrożenia nie powiodła się dla nowej wersji moda.");

                var dependencyResults = await dependencyChecks.CheckAsync(
                    game,
                    currentMods,
                    deployment,
                    cancellationToken: cancellationToken);
                if (HasNewRequiredDependencyFailure(dependenciesBefore, dependencyResults))
                    throw new InvalidOperationException(
                        "Końcowy CHECK wykrył nową, potwierdzoną niespełnioną zależność wymaganą.");

                var conflictsAfter = await conflictChecks.CheckAsync(game, currentMods, cancellationToken);
                if (HasNewConfirmedConflict(conflictsBefore, conflictsAfter))
                    throw new InvalidOperationException(
                        "Końcowy WALKI wykrył nowy, potwierdzony konflikt wymagający decyzji użytkownika.");
                updateWarnings.AddRange(GetDependencyWarnings(dependenciesBefore, dependencyResults));
                updateWarnings.AddRange(GetConflictWarnings(conflictsBefore, conflictsAfter));
                var finalLoadOrder = await loadOrders.EvaluatePlannedAsync(game, currentMods, cancellationToken);
                if (HasNewBlockingLoadOrderProblem(oldLoadOrder, finalLoadOrder))
                    throw new InvalidOperationException(
                        "Końcowy SORT wykrył nowy problem potwierdzonej kolejności ładowania.");
                updateWarnings.AddRange(GetNewLoadOrderWarnings(oldLoadOrder, finalLoadOrder));

                var verifiedSource = source with
                {
                    InstalledVersion = update.AvailableVersion,
                    DownloadedFileId = update.AvailableFileId,
                    LastVerifiedAt = DateTimeOffset.UtcNow
                };
                if (source.Status == ConnectSourceStatus.Manual)
                {
                    await sources.SetManualSourceAsync(verifiedSource, cancellationToken);
                }
                else if (!await sources.SaveVerifiedSourceAsync(verifiedSource, cancellationToken))
                {
                    throw new InvalidOperationException(
                        "Źródło CONNECT zmieniło się podczas aktualizacji; zapisano rollback zamiast nadpisywać nowe dane.");
                }
                oldSourceUpdated = true;

                await updateDetection.InvalidateAsync(game.Id, mod.Id, cancellationToken);
                var updateCheck = await updateDetection.CheckModAsync(
                    game.Id,
                    mod.Id,
                    force: true,
                    cancellationToken);
                if (modShieldResults is not null)
                {
                    await modShieldResults.RecordAsync(
                        updatedMod,
                        prepared.ArchiveScan!,
                        prepared.ExtractedScan,
                        cancellationToken);
                }
                if (!string.IsNullOrWhiteSpace(mod.ArchivePath)
                    && !string.IsNullOrWhiteSpace(updatedMod.ArchivePath)
                    && !PathEquals(mod.ArchivePath, updatedMod.ArchivePath))
                {
                    await VerifyTransactionBackupAsync(updateTransaction, mod, cancellationToken);
                    await warehouse.RemoveArchiveAsync(
                        game,
                        updatedMod,
                        mod.ArchivePath,
                        updateTransaction.OldArchiveSha256!,
                        cancellationToken);
                }
                await SaveTransactionStateAsync(
                    updateTransaction,
                    ModUpdateTransactionState.Completed,
                    null,
                    cancellationToken);
                transactionCompleted = true;
                if (oldWorkMoved && oldWorkBackupPath is not null && oldWorkSha256 is not null)
                {
                    var cleanupWarning = await CleanupPreviousWorkAsync(
                        warehouse.ModsDirectory, oldWorkBackupPath, oldWorkSha256);
                    if (cleanupWarning is not null)
                        updateWarnings.Add(cleanupWarning);
                }
                var syncMessage = updateCheck.Status == ModUpdateStatus.UpToDate
                    ? " Wersja źródłowa CONNECT została ponownie sprawdzona."
                    : " Wdrożenie zweryfikowano, ale ponowne sprawdzenie dostępności aktualizacji wymaga późniejszej synchronizacji.";
                Report(progress, update, ModUpdateApplyPhase.Completed,
                    "Aktualizacja zakończona i wdrożenie zweryfikowane.",
                    100,
                    shieldStatus);
                return new ModUpdateApplyResult
                {
                    Succeeded = true,
                    GameId = update.GameId,
                    ModId = update.ModId,
                    Message = "Aktualizacja została zainstalowana."
                        + FormatWarnings(updateWarnings)
                        + syncMessage,
                    ShieldStatus = shieldStatus,
                    RollbackCompleted = null
                };
            }
            catch (Exception exception) when (!transactionCompleted)
            {
                if (exception is RelayShieldThreatException)
                    shieldStatus = ModUpdateShieldStatus.ThreatDetected;
                else if (shieldStatus == ModUpdateShieldStatus.Verifying)
                    shieldStatus = ModUpdateShieldStatus.Failed;

                var rollbackErrors = await RollBackAsync(
                    game,
                    mod,
                    source,
                    update,
                    updateTransaction,
                    oldWorkBackupPath,
                    activeWorkPath,
                    stagedWorkSha256,
                    updateTransaction?.WorkManifestPath,
                    oldWorkMoved,
                    newWorkMoved,
                    withdrawalAttempted,
                    oldModPersistedAsNew,
                    newVersionInstalled || installResult?.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase) == true,
                    oldSourceUpdated,
                    CancellationToken.None);
                var rollbackCompleted = rollbackErrors.Count == 0;
                if (updateTransaction is not null)
                {
                    await SaveTransactionStateAsync(
                        updateTransaction,
                        rollbackCompleted
                            ? ModUpdateTransactionState.Recovered
                            : ModUpdateTransactionState.RecoveryFailed,
                        rollbackCompleted ? exception.Message : string.Join(" ", rollbackErrors),
                        CancellationToken.None);
                }
                var message = exception is RelayShieldThreatException shieldThreat
                    ? shieldThreat.Message
                    : exception.Message;
                if (rollbackCompleted && (withdrawalAttempted || oldModPersistedAsNew))
                    message += " Poprzednia wersja została przywrócona.";
                else if (!rollbackCompleted)
                    message += " Rollback jest niepełny: " + string.Join(" ", rollbackErrors);

                Report(progress, update, ModUpdateApplyPhase.Failed, message, shieldStatus: shieldStatus);
                return new ModUpdateApplyResult
                {
                    Succeeded = false,
                    GameId = update.GameId,
                    ModId = update.ModId,
                    Message = message,
                    ShieldStatus = shieldStatus,
                    RollbackCompleted = withdrawalAttempted || oldModPersistedAsNew
                        ? rollbackCompleted
                        : null
                };
            }
            finally
            {
                if (downloadedPath is not null
                    && manuallySelectedArchivePath is null
                    && File.Exists(downloadedPath))
                {
                    File.Delete(downloadedPath);
                }
                if (Directory.Exists(temporaryDirectory))
                    Directory.Delete(temporaryDirectory, recursive: true);
                if (stagedWorkDirectory is not null
                    && (activeWorkPath is null || !PathEquals(stagedWorkDirectory, activeWorkPath))
                    && Directory.Exists(stagedWorkDirectory))
                {
                    ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, stagedWorkDirectory);
                    if (string.IsNullOrWhiteSpace(stagedWorkSha256)
                        || !string.Equals(
                            stagedWorkSha256,
                            await CalculateWorkFingerprintAsync(stagedWorkDirectory, CancellationToken.None),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException(
                            "Katalog przygotowanej aktualizacji zmienił się; zachowano jego zawartość do sprawdzenia.");
                    }
                    Directory.Delete(stagedWorkDirectory, recursive: true);
                }
            }
        }
    }

    private static async Task<string?> CleanupPreviousWorkAsync(
        string warehouseDirectory,
        string previousWorkDirectory,
        string expectedSha256)
    {
        try
        {
            ModLibraryService.EnsureNoReparsePoints(warehouseDirectory, previousWorkDirectory);
            var actualSha256 = await CalculateWorkFingerprintAsync(previousWorkDirectory, CancellationToken.None);
            if (!string.Equals(expectedSha256, actualSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Katalog poprzedniej wersji zmienił się po aktualizacji.");
            Directory.Delete(previousWorkDirectory, recursive: true);
            return null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return "Nie ukończono sprzątania katalogu poprzedniej wersji; jego pozostała zawartość wymaga sprawdzenia: "
                + exception.Message;
        }
    }

    public Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverInterruptedUpdatesAsync(
        CancellationToken cancellationToken = default) =>
        RecoverPendingUpdatesAsync(null, operationAlreadyHeld: false, cancellationToken);

    public async Task<ModPreviousVersionRestoreAvailability> GetPreviousVersionRestoreAvailabilityAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default)
    {
        if (updateTransactions is null || appDataPaths is null || loadOrders is null)
            return RestoreUnavailable("Nie są dostępne dziennik aktualizacji i katalog kopii zapasowych.");

        var transaction = await updateTransactions.GetLatestCompletedAsync(gameId, modId, cancellationToken);
        if (transaction is null
            || transaction.State is not (ModUpdateTransactionState.Completed or ModUpdateTransactionState.Recovered))
        {
            return RestoreUnavailable("Brak zakończonej aktualizacji z poprzednią wersją.");
        }

        var oldMod = JsonSerializer.Deserialize<Mod>(transaction.OldModJson)
            ?? throw new InvalidDataException("Dziennik aktualizacji nie zawiera poprzedniego rekordu moda.");
        var currentMod = (await mods.GetByGameAsync(gameId, cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == modId);
        if (currentMod is null || IsSameModVersion(currentMod, oldMod))
            return RestoreUnavailable("Poprzednia wersja jest już zainstalowana albo mod nie istnieje.");

        try
        {
            await VerifyTransactionBackupAsync(transaction, oldMod, cancellationToken);
            await EnsureExistingWorkSafeForRestoreAsync(transaction, oldMod, cancellationToken);
            return new ModPreviousVersionRestoreAvailability
            {
                IsAvailable = true,
                Version = oldMod.Version ?? oldMod.Identity?.Version,
                Diagnostic = "Poprzednie archiwum i katalog roboczy przeszły kontrolę SHA-256."
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return RestoreUnavailable("Kopia poprzedniej wersji nie przeszła weryfikacji: " + exception.Message);
        }
    }

    public async Task<ModInstallRecoveryResult> RestorePreviousVersionAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken = default)
    {
        if (updateTransactions is null || appDataPaths is null || loadOrders is null)
            return RestoreFailure(gameId, modId, "Mechanizmy dziennika, backupu lub SORT są niedostępne.");

        var transaction = await updateTransactions.GetLatestCompletedAsync(gameId, modId, cancellationToken);
        if (transaction is null
            || transaction.State is not (ModUpdateTransactionState.Completed or ModUpdateTransactionState.Recovered))
        {
            return RestoreFailure(gameId, modId, "Brak zakończonej aktualizacji do przywrócenia.");
        }

        var oldMod = JsonSerializer.Deserialize<Mod>(transaction.OldModJson)
            ?? throw new InvalidDataException("Dziennik aktualizacji nie zawiera poprzedniego rekordu moda.");
        var currentMod = (await mods.GetByGameAsync(gameId, cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == modId);
        if (currentMod is null || IsSameModVersion(currentMod, oldMod))
            return RestoreFailure(gameId, modId, "Poprzednia wersja jest już zainstalowana albo mod nie istnieje.");

        if (!gameOperations.TryBeginOperation(gameId, out var operation))
            return RestoreFailure(gameId, modId, "Inna operacja dla tej gry jest już w toku.");

        using (operation)
        {
            var latestTransaction = await updateTransactions.GetLatestCompletedAsync(
                gameId,
                modId,
                cancellationToken);
            var currentModAfterLock = (await mods.GetByGameAsync(gameId, cancellationToken))
                .FirstOrDefault(candidate => candidate.Id == modId);
            if (latestTransaction?.Id != transaction.Id
                || currentModAfterLock is null
                || IsSameModVersion(currentModAfterLock, oldMod))
            {
                return RestoreFailure(gameId, modId, "Stan moda lub kopii zmienił się przed przywracaniem.");
            }

            try
            {
                await VerifyTransactionBackupAsync(transaction, oldMod, cancellationToken);
                await EnsureExistingWorkSafeForRestoreAsync(transaction, oldMod, cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return RestoreFailure(gameId, modId, "Nie można bezpiecznie przywrócić kopii: " + exception.Message);
            }

            await updateTransactions.SaveAsync(transaction with
            {
                State = ModUpdateTransactionState.RecoveryFailed,
                UpdatedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "Użytkownik zażądał przywrócenia poprzedniej wersji."
            }, cancellationToken);

            var results = await RecoverPendingUpdatesAsync(
                transaction.Id,
                operationAlreadyHeld: true,
                cancellationToken);
            var result = results.FirstOrDefault()
                ?? RestoreFailure(gameId, modId, "Nie znaleziono transakcji do przywrócenia.");
            return result.RollbackCompleted
                ? result with { Description = "Przywrócono poprzednią wersję moda i zweryfikowano wdrożenie." }
                : result;
        }
    }

    private async Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverPendingUpdatesAsync(
        Guid? onlyTransactionId,
        bool operationAlreadyHeld,
        CancellationToken cancellationToken)
    {
        if (updateTransactions is null)
            return [];

        var pending = await updateTransactions.GetPendingAsync(cancellationToken);
        if (onlyTransactionId.HasValue)
            pending = pending.Where(transaction => transaction.Id == onlyTransactionId.Value).ToArray();
        var results = new List<ModInstallRecoveryResult>(pending.Count);
        if (appDataPaths is null || loadOrders is null)
        {
            return pending.Select(transaction => RecoveryResult(
                    transaction,
                    false,
                    "Brakuje wymaganych mechanizmów backupu lub SORT; odzyskiwanie pozostaje w kolejce."))
                .ToArray();
        }
        foreach (var transaction in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IDisposable? operation = null;
            if (!operationAlreadyHeld
                && !gameOperations.TryBeginOperation(transaction.GameId, out operation))
            {
                results.Add(RecoveryResult(
                    transaction,
                    false,
                    "Nie można odzyskać aktualizacji, ponieważ inna operacja dla tej gry jest w toku."));
                continue;
            }

            using (operation)
            {
                try
                {
                    var game = (await games.GetAllAsync(cancellationToken))
                        .FirstOrDefault(candidate => candidate.Id == transaction.GameId)
                        ?? throw new InvalidDataException("Nie znaleziono gry wskazanej w dzienniku aktualizacji.");
                    if (await runningGames.IsRunningAsync(game, cancellationToken))
                        throw new InvalidOperationException("Zamknij grę przed odzyskaniem przerwanej aktualizacji.");
                    if (await safeScan.HasPendingRecoveryAsync(game.Id, cancellationToken))
                        throw new InvalidOperationException("Najpierw wyjaśnij odzyskiwanie Safe Scan dla tej gry.");

                    var oldMod = JsonSerializer.Deserialize<Mod>(transaction.OldModJson)
                        ?? throw new InvalidDataException("Dziennik aktualizacji nie zawiera poprzedniego rekordu moda.");
                    var oldSource = JsonSerializer.Deserialize<ModConnectSource>(transaction.OldSourceJson)
                        ?? throw new InvalidDataException("Dziennik aktualizacji nie zawiera poprzedniego źródła CONNECT.");
                    if (oldMod.Id != transaction.ModId || oldMod.GameId != transaction.GameId
                        || oldSource.ModId != transaction.ModId || oldSource.GameId != transaction.GameId)
                    {
                        throw new InvalidDataException("Identyfikatory w dzienniku aktualizacji są niespójne.");
                    }

                    await VerifyTransactionBackupAsync(transaction, oldMod, cancellationToken);
                    await EnsureExistingWorkSafeForRestoreAsync(transaction, oldMod, cancellationToken);
                    var shieldResults = await ScanPreviousVersionAsync(
                        game,
                        oldMod,
                        transaction,
                        cancellationToken);
                    var currentModsBeforeRestore = await mods.GetByGameAsync(game.Id, cancellationToken);
                    var currentMod = currentModsBeforeRestore
                        .FirstOrDefault(candidate => candidate.Id == oldMod.Id);
                    var deploymentBeforeRestore = await library.VerifyDeploymentStateAsync(
                        game,
                        currentModsBeforeRestore,
                        cancellationToken);
                    var currentModIsActive = currentMod?.Status.Equals(
                        "AKTYWNY",
                        StringComparison.OrdinalIgnoreCase) == true;
                    var currentModIsUpdated = currentMod is not null
                        && (!string.Equals(currentMod.Version, oldMod.Version, StringComparison.Ordinal)
                            || !string.Equals(
                                currentMod.ArchivePath,
                                oldMod.ArchivePath,
                                OperatingSystem.IsWindows()
                                    ? StringComparison.OrdinalIgnoreCase
                                    : StringComparison.Ordinal));
                    if (!currentModIsActive
                        && !currentModIsUpdated
                        && deploymentBeforeRestore.Issues.Any(issue =>
                            issue.GameId == game.Id
                            && (issue.ModId == oldMod.Id || issue.ModId is null)))
                    {
                        throw new InvalidOperationException(
                            "Nie można potwierdzić bieżącego wdrożenia przed odzyskiwaniem; plików nie zmieniono.");
                    }
                    if ((currentModIsActive || currentModIsUpdated) && currentMod is not null)
                    {
                        var withdrawn = await library.DisableAsync(currentMod, cancellationToken);
                        if (!withdrawn.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase)
                            || !string.IsNullOrWhiteSpace(withdrawn.ErrorMessage))
                        {
                            throw new InvalidOperationException(
                                withdrawn.ErrorMessage ?? "Nie udało się bezpiecznie wycofać bieżącego wdrożenia.");
                        }
                    }

                    await RestoreArchiveFromTransactionBackupAsync(
                        game,
                        oldMod,
                        transaction,
                        cancellationToken);
                    await warehouse.RestoreArchiveAsync(game, oldMod, cancellationToken);
                    if (string.IsNullOrWhiteSpace(oldMod.ArchivePath))
                        throw new InvalidDataException("Dziennik aktualizacji nie zawiera ścieżki poprzedniego archiwum.");
                    var actualArchiveHash = await CalculateSha256Async(oldMod.ArchivePath!, cancellationToken);
                    if (!string.Equals(
                            transaction.OldArchiveSha256,
                            actualArchiveHash,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("Poprzednie archiwum nie przeszło kontroli SHA-256.");
                    }

                    await RestoreWorkDirectoryAsync(transaction, oldMod, cancellationToken);
                    await mods.UpsertAsync(oldMod with { Status = "WYŁĄCZONY" }, cancellationToken);
                    if (modShieldResults is not null)
                    {
                        await modShieldResults.RecordAsync(
                            oldMod,
                            shieldResults.Archive,
                            shieldResults.Work,
                            cancellationToken);
                    }
                    if (oldSource.Status == ConnectSourceStatus.Manual)
                    {
                        await sources.SetManualSourceAsync(oldSource, cancellationToken);
                    }
                    else if (!await sources.SaveVerifiedSourceAsync(oldSource, cancellationToken))
                    {
                        throw new InvalidOperationException("Nie udało się przywrócić poprzedniego źródła CONNECT.");
                    }

                    if (transaction.WasActive)
                    {
                        var restored = await library.InstallAsync(
                            oldMod,
                            game.InstallPath,
                            cancellationToken: cancellationToken);
                        if (!restored.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                            || !string.IsNullOrWhiteSpace(restored.ErrorMessage))
                        {
                            throw new InvalidOperationException(
                                restored.ErrorMessage ?? "Nie udało się ponownie wdrożyć poprzedniej wersji.");
                        }
                        await mods.UpsertAsync(WithInstallResult(oldMod, restored), cancellationToken);
                    }
                    else
                    {
                        await mods.UpsertAsync(oldMod with { Status = "WYŁĄCZONY" }, cancellationToken);
                    }

                    var currentMods = await mods.GetByGameAsync(game.Id, cancellationToken);
                    var deployment = await library.VerifyDeploymentStateAsync(game, currentMods, cancellationToken);
                    if (deployment.Issues.Any(issue =>
                            issue.GameId == game.Id && issue.ModId == oldMod.Id))
                    {
                        throw new InvalidOperationException(
                            "Końcowa weryfikacja wdrożenia poprzedniej wersji nie powiodła się.");
                    }
                    var dependencyBaseline = JsonSerializer.Deserialize<List<ModDependencyCheckRecord>>(
                        transaction.DependencySnapshotJson)
                        ?? [];
                    var dependencyResults = await dependencyChecks.CheckAsync(
                        game,
                        currentMods,
                        deployment,
                        cancellationToken: cancellationToken);
                    if (HasNewRequiredDependencyFailure(dependencyBaseline, dependencyResults))
                        throw new InvalidOperationException(
                            "Odzyskana wersja wprowadziła nowy potwierdzony problem CHECK.");

                    var conflictBaseline = JsonSerializer.Deserialize<ModConflictCheckRecord>(
                        transaction.ConflictSnapshotJson);
                    var conflictResults = await conflictChecks.CheckAsync(game, currentMods, cancellationToken);
                    if (HasNewConfirmedConflict(conflictBaseline, conflictResults))
                        throw new InvalidOperationException(
                            "Odzyskana wersja wprowadziła nowy potwierdzony konflikt WALKI.");

                    var loadOrderBaseline = JsonSerializer.Deserialize<ModLoadOrderRecord>(
                        transaction.LoadOrderSnapshotJson)
                        ?? throw new InvalidDataException("Dziennik aktualizacji nie zawiera snapshotu SORT.");
                    var restoredLoadOrder = await loadOrders!.EvaluatePlannedAsync(
                        game,
                        currentMods,
                        cancellationToken);
                    if (HasNewBlockingLoadOrderProblem(loadOrderBaseline, restoredLoadOrder))
                        throw new InvalidOperationException(
                            "Odzyskana wersja wprowadziła nowy potwierdzony problem SORT.");

                    await updateDetection.InvalidateAsync(game.Id, oldMod.Id, cancellationToken);
                    await SaveTransactionStateAsync(
                        transaction,
                        ModUpdateTransactionState.Recovered,
                        null,
                        cancellationToken);
                    results.Add(RecoveryResult(
                        transaction,
                        true,
                        "Przerwana aktualizacja została bezpiecznie wycofana."));
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested)
                {
                    await SaveTransactionStateAsync(
                        transaction,
                        ModUpdateTransactionState.RecoveryFailed,
                        exception.Message,
                        CancellationToken.None);
                    results.Add(RecoveryResult(
                        transaction,
                        false,
                        "Nie udało się bezpiecznie odzyskać aktualizacji: " + exception.Message));
                }
            }
        }
        return results;
    }

    private async Task<IReadOnlyList<string>> RollBackAsync(
        Game game,
        Mod oldMod,
        ModConnectSource oldSource,
        ModUpdateNotification update,
        ModUpdateTransaction? updateTransaction,
        string? oldWorkBackupPath,
        string? activeWorkPath,
        string? stagedWorkSha256,
        string? oldWorkManifestPath,
        bool oldWorkMoved,
        bool newWorkMoved,
        bool withdrawalAttempted,
        bool oldModPersistedAsNew,
        bool newVersionInstalled,
        bool sourceUpdated,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        if (updateTransaction is not null)
        {
            try
            {
                await RestoreArchiveFromTransactionBackupAsync(
                    game,
                    oldMod,
                    updateTransaction,
                    CancellationToken.None);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                errors.Add("Nie można przywrócić archiwum poprzedniej wersji: " + exception.Message);
                return errors;
            }
        }

        if (oldWorkMoved)
        {
            try
            {
                if (oldWorkBackupPath is null || !Directory.Exists(oldWorkBackupPath)
                    || oldWorkManifestPath is null)
                    throw new InvalidDataException("Brakuje katalogu lub manifestu poprzedniej wersji.");
                ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, oldWorkBackupPath);
                await VerifyDirectorySnapshotAsync(
                    oldWorkBackupPath, oldWorkManifestPath, cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                errors.Add("Nie można zweryfikować poprzedniego katalogu roboczego: " + exception.Message);
                return errors;
            }
        }
        Mod? newMod = null;
        try
        {
            newMod = (await mods.GetByGameAsync(game.Id, cancellationToken))
                .FirstOrDefault(candidate => candidate.Id == oldMod.Id);
            if (newVersionInstalled)
            {
                if (newMod is null)
                {
                    errors.Add("Nie znaleziono rekordu nowej wersji; jej wdrożenie wymaga ręcznej weryfikacji.");
                    return errors;
                }
                var disabled = await library.DisableAsync(newMod, CancellationToken.None);
                if (!disabled.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace(disabled.ErrorMessage))
                {
                    errors.Add(disabled.ErrorMessage ?? "Nie udało się wycofać nowej wersji.");
                    return errors;
                }
            }
        }
        catch (Exception exception)
        {
            errors.Add("Nie udało się wycofać nowego wdrożenia: " + exception.Message);
            return errors;
        }

        try
        {
            if (newWorkMoved && activeWorkPath is not null && Directory.Exists(activeWorkPath))
            {
                ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, activeWorkPath);
                var actualWorkSha256 = await CalculateWorkFingerprintAsync(
                    activeWorkPath, cancellationToken);
                if (string.IsNullOrWhiteSpace(stagedWorkSha256)
                    || !string.Equals(stagedWorkSha256, actualWorkSha256, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("Katalog roboczy nowej wersji zmienił się lub nie ma potwierdzonego skrótu; zachowano jego zawartość.");
                    return errors;
                }
                Directory.Delete(activeWorkPath, recursive: true);
            }
            if (oldWorkMoved
                && oldWorkBackupPath is not null
                && Directory.Exists(oldWorkBackupPath)
                && activeWorkPath is not null)
            {
                if (Directory.Exists(activeWorkPath))
                    throw new IOException("Nie można przywrócić poprzedniego katalogu roboczego; ścieżka docelowa jest zajęta.");
                Directory.Move(oldWorkBackupPath, activeWorkPath);
            }
        }
        catch (Exception exception)
        {
            errors.Add("Nie udało się przywrócić katalogu roboczego: " + exception.Message);
        }

        if (oldModPersistedAsNew)
        {
            try
            {
                await mods.UpsertAsync(oldMod, CancellationToken.None);
            }
            catch (Exception exception)
            {
                errors.Add("Nie udało się przywrócić rekordu moda: " + exception.Message);
            }
        }

        if (withdrawalAttempted && oldMod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var restored = await library.InstallAsync(
                    oldMod,
                    game.InstallPath,
                    cancellationToken: CancellationToken.None);
                if (!restored.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(restored.ErrorMessage ?? "Nie udało się ponownie wdrożyć poprzedniej wersji.");
                }
                else
                {
                    await mods.UpsertAsync(WithInstallResult(oldMod, restored), CancellationToken.None);
                }
            }
            catch (Exception exception)
            {
                errors.Add("Nie udało się ponownie wdrożyć poprzedniej wersji: " + exception.Message);
            }
        }

        if (sourceUpdated)
        {
            try
            {
                if (oldSource.Status == ConnectSourceStatus.Manual)
                    await sources.SetManualSourceAsync(oldSource, CancellationToken.None);
                else if (!await sources.SaveVerifiedSourceAsync(oldSource, CancellationToken.None))
                    errors.Add("Nie udało się przywrócić źródła CONNECT: aktualne źródło zostało zmienione i nie może zostać nadpisane.");
            }
            catch (Exception exception)
            {
                errors.Add("Nie udało się przywrócić źródła CONNECT: " + exception.Message);
            }
        }

        try
        {
            if (oldModPersistedAsNew || withdrawalAttempted)
            {
                var restoredMods = await mods.GetByGameAsync(game.Id, CancellationToken.None);
                var deployment = await library.VerifyDeploymentStateAsync(game, restoredMods, CancellationToken.None);
                if (deployment.Issues.Any(issue => issue.GameId == game.Id && issue.ModId == oldMod.Id))
                    errors.Add("Końcowa weryfikacja poprzedniego wdrożenia nie powiodła się.");
            }
        }
        catch (Exception exception)
        {
            errors.Add("Nie udało się zweryfikować rollbacku: " + exception.Message);
        }

        return errors;
    }

    private async Task RestoreArchiveFromTransactionBackupAsync(
        Game game,
        Mod oldMod,
        ModUpdateTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (appDataPaths is null
            || !IsWithinDirectory(appDataPaths.BackupsDirectory, transaction.BackupDirectory)
            || string.IsNullOrWhiteSpace(transaction.OldArchivePath)
            || string.IsNullOrWhiteSpace(transaction.OldArchiveSha256)
            || !IsWithinDirectory(warehouse.ModsDirectory, transaction.OldArchivePath))
        {
            throw new InvalidDataException("Dziennik aktualizacji nie zawiera ścieżek bezpiecznej kopii archiwum.");
        }

        var archiveBackupPath = Path.Combine(transaction.BackupDirectory, "previous.archive");
        ModLibraryService.EnsureNoReparsePoints(appDataPaths.BackupsDirectory, archiveBackupPath);
        await VerifyFileSha256Async(archiveBackupPath, transaction.OldArchiveSha256, cancellationToken);

        if (string.IsNullOrWhiteSpace(oldMod.ArchivePath)
            || !PathEquals(oldMod.ArchivePath, transaction.OldArchivePath))
        {
            throw new InvalidDataException("Ścieżka archiwum nie zgadza się z poprzednim rekordem moda.");
        }

        if (File.Exists(oldMod.ArchivePath))
        {
            ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, oldMod.ArchivePath);
            var actualHash = await CalculateSha256Async(oldMod.ArchivePath, cancellationToken);
            if (!actualHash.Equals(transaction.OldArchiveSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Istniejący plik poprzedniego archiwum zmienił się; zachowano jego zawartość.");
            await warehouse.StoreArchiveAsync(game, oldMod, oldMod.ArchivePath, cancellationToken);
            return;
        }

        var restoreDirectory = Path.Combine(
            transaction.BackupDirectory,
            "restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(restoreDirectory);
        try
        {
            var restoreSource = Path.Combine(restoreDirectory, Path.GetFileName(oldMod.ArchivePath));
            await CopyVerifiedFileAsync(
                archiveBackupPath,
                restoreSource,
                transaction.OldArchiveSha256,
                cancellationToken,
                new FileInfo(archiveBackupPath).Length);
            var restoredPath = await warehouse.StoreArchiveAsync(
                game,
                oldMod,
                restoreSource,
                cancellationToken);
            if (!PathEquals(restoredPath, oldMod.ArchivePath))
                throw new IOException("Poprzednie archiwum nie mogło zostać przywrócone pod dotychczasową ścieżką.");
        }
        finally
        {
            if (Directory.Exists(restoreDirectory))
                Directory.Delete(restoreDirectory, recursive: true);
        }
    }

    private async Task<ModUpdateTransaction> CreateUpdateTransactionAsync(
        Game game,
        Mod mod,
        ModConnectSource source,
        ModConfigurationSnapshot configurationSnapshot,
        IReadOnlyList<Bag> bagSnapshots,
        IReadOnlyList<ModDependencyCheckRecord> dependencySnapshot,
        ModConflictCheckRecord conflictSnapshot,
        ModLoadOrderRecord loadOrderSnapshot,
        CancellationToken cancellationToken)
    {
        if (updateTransactions is null || appDataPaths is null)
            throw new InvalidOperationException("The update transaction store is unavailable.");
        if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
            throw new FileNotFoundException("The previous mod archive is unavailable.", mod.ArchivePath);

        var transactionId = Guid.NewGuid();
        var backupDirectory = Path.Combine(
            appDataPaths.BackupsDirectory,
            "Updates",
            game.Id.ToString("N"),
            mod.Id.ToString("N"),
            transactionId.ToString("N"));
        Directory.CreateDirectory(backupDirectory);
        ModLibraryService.EnsureNoReparsePoints(appDataPaths.BackupsDirectory, backupDirectory);
        ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, mod.ArchivePath);

        var archiveSha256 = await CalculateSha256Async(mod.ArchivePath, cancellationToken);
        if (mod.Identity is not null
            && !string.Equals(
                mod.Identity.ArchiveSha256,
                archiveSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Poprzednie archiwum nie odpowiada fingerprintowi IDENTITY CORE.");
        }
        var archiveBackupPath = Path.Combine(backupDirectory, "previous.archive");
        await CopyVerifiedFileAsync(
            mod.ArchivePath,
            archiveBackupPath,
            archiveSha256,
            cancellationToken,
            new FileInfo(mod.ArchivePath).Length);

        var oldWorkDirectory = ModLibraryService.GetWorkDirectory(mod.ArchivePath, false);
        string? workBackupDirectory = null;
        string? manifestPath = null;
        if (Directory.Exists(oldWorkDirectory))
        {
            ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, oldWorkDirectory);
            workBackupDirectory = Path.Combine(backupDirectory, "previous-work");
            var files = await CopyDirectorySnapshotAsync(
                oldWorkDirectory,
                workBackupDirectory,
                warehouse.ModsDirectory,
                cancellationToken);
            manifestPath = Path.Combine(backupDirectory, "work-manifest.json");
            await WriteJsonAtomicallyAsync(manifestPath, files, cancellationToken);
        }
        else if (!mod.Format.Equals("PCK", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Nie znaleziono katalogu roboczego poprzedniej wersji; nie można zagwarantować jej odzyskania.");
        }

        var now = DateTimeOffset.UtcNow;
        var transaction = new ModUpdateTransaction
        {
            Id = transactionId,
            GameId = game.Id,
            ModId = mod.Id,
            ModName = mod.Name,
            State = ModUpdateTransactionState.Prepared,
            BackupDirectory = backupDirectory,
            OldModJson = JsonSerializer.Serialize(mod),
            OldSourceJson = JsonSerializer.Serialize(source),
            OldArchivePath = mod.ArchivePath,
            OldArchiveSha256 = archiveSha256,
            OldWorkDirectory = oldWorkDirectory,
            OldWorkBackupDirectory = workBackupDirectory,
            WorkManifestPath = manifestPath,
            ConfigurationSnapshotId = configurationSnapshot.Id,
            BagsSnapshotJson = JsonSerializer.Serialize(bagSnapshots),
            DependencySnapshotJson = JsonSerializer.Serialize(dependencySnapshot),
            ConflictSnapshotJson = JsonSerializer.Serialize(conflictSnapshot),
            LoadOrderSnapshotJson = JsonSerializer.Serialize(loadOrderSnapshot),
            WasActive = mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase),
            StartedAt = now,
            UpdatedAt = now
        };
        await updateTransactions.SaveAsync(transaction, cancellationToken);
        return transaction;
    }

    private async Task SaveTransactionStateAsync(
        ModUpdateTransaction transaction,
        ModUpdateTransactionState state,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        if (updateTransactions is null)
            throw new InvalidOperationException("The update transaction store is unavailable.");
        await updateTransactions.SaveAsync(transaction with
        {
            State = state,
            UpdatedAt = DateTimeOffset.UtcNow,
            ErrorMessage = errorMessage
        }, cancellationToken);
    }

    private async Task VerifyTransactionBackupAsync(
        ModUpdateTransaction transaction,
        Mod oldMod,
        CancellationToken cancellationToken)
    {
        if (appDataPaths is null
            || !IsWithinDirectory(appDataPaths.BackupsDirectory, transaction.BackupDirectory))
        {
            throw new InvalidDataException("Ścieżka kopii aktualizacji znajduje się poza katalogiem Backups.");
        }
        ModLibraryService.EnsureNoReparsePoints(appDataPaths.BackupsDirectory, transaction.BackupDirectory);
        if (string.IsNullOrWhiteSpace(transaction.OldArchiveSha256))
            throw new InvalidDataException("Dziennik aktualizacji nie zawiera SHA-256 poprzedniego archiwum.");
        if (string.IsNullOrWhiteSpace(oldMod.ArchivePath)
            || string.IsNullOrWhiteSpace(transaction.OldArchivePath)
            || !PathEquals(oldMod.ArchivePath, transaction.OldArchivePath))
        {
            throw new InvalidDataException("Ścieżka archiwum nie zgadza się z rekordem poprzedniej wersji.");
        }

        var archiveBackupPath = Path.Combine(transaction.BackupDirectory, "previous.archive");
        await VerifyFileSha256Async(archiveBackupPath, transaction.OldArchiveSha256, cancellationToken);
        if (transaction.OldWorkBackupDirectory is null)
        {
            if (!oldMod.Format.Equals("PCK", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Brakuje kopii roboczej poprzedniej wersji moda.");
            return;
        }
        if (transaction.WorkManifestPath is null
            || !IsWithinDirectory(transaction.BackupDirectory, transaction.OldWorkBackupDirectory)
            || !IsWithinDirectory(transaction.BackupDirectory, transaction.WorkManifestPath))
        {
            throw new InvalidDataException("Ścieżki kopii roboczej nie odpowiadają dziennikowi aktualizacji.");
        }

        await VerifyDirectorySnapshotAsync(
            transaction.OldWorkBackupDirectory,
            transaction.WorkManifestPath,
            cancellationToken);
    }

    private async Task<PreviousVersionShieldResults> ScanPreviousVersionAsync(
        Game game,
        Mod oldMod,
        ModUpdateTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (relayShield is null)
            throw new InvalidOperationException("R SHIELD nie jest dostępny do weryfikacji poprzedniej wersji.");

        var status = await relayShield.GetStatusAsync(cancellationToken);
        if (!status.IsAvailable || !status.IsEnabled)
            throw new InvalidOperationException(
                status.ErrorMessage ?? "Microsoft Defender jest niedostępny lub wyłączony.");

        var archivePath = Path.Combine(transaction.BackupDirectory, "previous.archive");
        var archiveScan = await relayShield.ScanAsync(
            archivePath,
            cancellationToken,
            game.Id,
            oldMod.Id);
        if (!IsConfirmedClean(archiveScan))
            throw new InvalidOperationException(
                "Poprzednie archiwum nie przeszło pomyślnej weryfikacji R SHIELD.");

        RelayShieldScanResult? workScan = null;
        if (transaction.OldWorkBackupDirectory is not null)
        {
            workScan = await relayShield.ScanAsync(
                transaction.OldWorkBackupDirectory,
                cancellationToken,
                game.Id,
                oldMod.Id);
            if (!IsConfirmedClean(workScan))
                throw new InvalidOperationException(
                    "Zawartość poprzedniej wersji nie przeszła pomyślnej weryfikacji R SHIELD.");
        }

        return new PreviousVersionShieldResults(archiveScan, workScan);
    }

    private async Task RestoreWorkDirectoryAsync(
        ModUpdateTransaction transaction,
        Mod oldMod,
        CancellationToken cancellationToken)
    {
        await EnsureExistingWorkSafeForRestoreAsync(transaction, oldMod, cancellationToken);
        var canonicalWorkDirectory = ModLibraryService.GetWorkDirectory(oldMod.ArchivePath!, false);
        if (Directory.Exists(canonicalWorkDirectory) || transaction.OldWorkBackupDirectory is null)
            return;
        if (!Directory.Exists(transaction.OldWorkBackupDirectory))
            throw new DirectoryNotFoundException("Brakuje kopii roboczej poprzedniej wersji.");
        if (transaction.WorkManifestPath is null)
            throw new InvalidDataException("Brakuje manifestu SHA-256 kopii roboczej.");
        CopyDirectory(transaction.OldWorkBackupDirectory, canonicalWorkDirectory);
        await VerifyDirectorySnapshotAsync(
            canonicalWorkDirectory,
            transaction.WorkManifestPath,
            cancellationToken);
    }

    private async Task EnsureExistingWorkSafeForRestoreAsync(
        ModUpdateTransaction transaction,
        Mod oldMod,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(oldMod.ArchivePath)
            || !PathEquals(
                ModLibraryService.GetWorkDirectory(oldMod.ArchivePath, false),
                transaction.OldWorkDirectory ?? string.Empty))
        {
            throw new InvalidDataException("Katalog roboczy nie odpowiada archiwum poprzedniej wersji.");
        }
        var canonicalWorkDirectory = ModLibraryService.GetWorkDirectory(oldMod.ArchivePath, false);
        if (!IsWithinDirectory(warehouse.ModsDirectory, canonicalWorkDirectory))
            throw new InvalidDataException("Katalog roboczy poprzedniej wersji znajduje się poza STORAGE.");

        if (Directory.Exists(canonicalWorkDirectory))
        {
            ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, canonicalWorkDirectory);
            if (transaction.OldWorkBackupDirectory is null)
            {
                if (EnumerateVerifiedFiles(canonicalWorkDirectory).Count != 0)
                    throw new InvalidDataException(
                        "Katalog roboczy zawiera nieznane pliki; przywracanie zostało wstrzymane bez ich usuwania.");
                return;
            }
            if (transaction.WorkManifestPath is null)
                throw new InvalidDataException("Brakuje manifestu SHA-256 kopii roboczej.");
            try
            {
                await VerifyDirectorySnapshotAsync(
                    canonicalWorkDirectory, transaction.WorkManifestPath, cancellationToken);
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException(
                    "Katalog roboczy różni się od kopii poprzedniej wersji; przywracanie zostało wstrzymane bez usuwania plików.",
                    exception);
            }
        }
    }

    private static async Task<IReadOnlyList<UpdateBackupFile>> CopyDirectorySnapshotAsync(
        string sourceDirectory,
        string destinationDirectory,
        string trustedRoot,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDirectory);
        var files = new List<UpdateBackupFile>();
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(sourceDirectory);
        while (pendingDirectories.TryPop(out var currentDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(currentDirectory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Nie można utworzyć niezależnej kopii z dowiązania: {entry}");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pendingDirectories.Push(entry);
                    continue;
                }

                var relativePath = Path.GetRelativePath(sourceDirectory, entry);
                if (!IsSafeRelativePath(relativePath))
                    throw new InvalidDataException("Nieprawidłowa ścieżka w katalogu roboczym moda.");
                var destination = Path.GetFullPath(Path.Combine(destinationDirectory, relativePath));
                if (!IsWithinDirectory(destinationDirectory, destination))
                    throw new InvalidDataException("Ścieżka pliku kopii roboczej wychodzi poza katalog kopii.");
                ModLibraryService.EnsureNoReparsePoints(trustedRoot, entry);
                var size = new FileInfo(entry).Length;
                var hash = await CalculateSha256Async(entry, cancellationToken);
                await CopyVerifiedFileAsync(entry, destination, hash, cancellationToken, size);
                files.Add(new UpdateBackupFile(relativePath, hash, size));
            }
        }
        return files;
    }

    private static async Task VerifyDirectorySnapshotAsync(
        string backupDirectory,
        string manifestPath,
        CancellationToken cancellationToken)
    {
        if ((File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Manifest kopii roboczej nie jest zwykłym plikiem lokalnym.");
        await using var manifestStream = File.OpenRead(manifestPath);
        var files = await JsonSerializer.DeserializeAsync<List<UpdateBackupFile>>(
            manifestStream,
            cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("Manifest kopii roboczej jest pusty.");
        var actualFiles = EnumerateVerifiedFiles(backupDirectory)
            .Select(path => Path.GetRelativePath(backupDirectory, path))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Any(file => !IsSafeRelativePath(file.RelativePath)))
            throw new InvalidDataException("Manifest kopii zawiera nieprawidłową ścieżkę.");
        var expectedFiles = files.Select(file => file.RelativePath)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!actualFiles.SequenceEqual(expectedFiles, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Zawartość kopii roboczej różni się od jej manifestu.");
        foreach (var file in files)
        {
            var path = Path.GetFullPath(Path.Combine(backupDirectory, file.RelativePath));
            if (!IsWithinDirectory(backupDirectory, path))
                throw new InvalidDataException("Manifest kopii wskazuje poza katalog backupu.");
            await VerifyFileSha256Async(path, file.Sha256, cancellationToken, file.Size);
        }
    }

    private static IReadOnlyList<string> EnumerateVerifiedFiles(string rootDirectory)
    {
        var files = new List<string>();
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(rootDirectory);
        while (pendingDirectories.TryPop(out var currentDirectory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(currentDirectory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Wykryto dowiązanie w kopii roboczej: {entry}");
                if ((attributes & FileAttributes.Directory) != 0)
                    pendingDirectories.Push(entry);
                else
                    files.Add(entry);
            }
        }
        return files;
    }

    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDirectory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Nie można przywrócić dowiązania z kopii roboczej: {entry}");
            var destination = Path.Combine(destinationDirectory, Path.GetFileName(entry));
            if ((attributes & FileAttributes.Directory) != 0)
                CopyDirectory(entry, destination);
            else
                File.Copy(entry, destination, overwrite: false);
        }
    }

    private static async Task CopyVerifiedFileAsync(
        string source,
        string destination,
        string expectedSha256,
        CancellationToken cancellationToken,
        long? expectedSize = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using (var input = new FileStream(
                         source,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.Read,
                         81920,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var output = new FileStream(
                         destination,
                         FileMode.CreateNew,
                         FileAccess.Write,
                         FileShare.None,
                         81920,
                         FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await input.CopyToAsync(output, cancellationToken);
            await output.FlushAsync(cancellationToken);
        }
        await VerifyFileSha256Async(destination, expectedSha256, cancellationToken, expectedSize);
    }

    private static async Task VerifyFileSha256Async(
        string path,
        string expectedSha256,
        CancellationToken cancellationToken,
        long? expectedSize = null)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Brakuje pliku w kopii aktualizacji.", path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Plik kopii aktualizacji jest dowiązaniem: {path}");
        var info = new FileInfo(path);
        if (expectedSize is not null && info.Length != expectedSize.Value)
            throw new InvalidDataException($"Rozmiar pliku w kopii nie zgadza się: {path}");
        var actualSha256 = await CalculateSha256Async(path, cancellationToken);
        if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Plik w kopii aktualizacji nie przeszedł kontroli SHA-256: {path}");
    }

    private static async Task<string> CalculateSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private static async Task<string> CalculateWorkFingerprintAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        var contentHash = await RelayShieldService.CalculateTargetHashAsync(directory, cancellationToken);
        if (string.IsNullOrEmpty(contentHash))
            throw new DirectoryNotFoundException("Nie znaleziono katalogu roboczego aktualizacji.");
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var child in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Katalog roboczy zawiera dowiązanie: {child}");
                directories.Add(Path.GetRelativePath(directory, child).Replace('\\', '/'));
                pending.Push(child);
            }
        }
        directories.Sort(StringComparer.Ordinal);
        var snapshot = JsonSerializer.Serialize(new { contentHash, directories });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot))).ToLowerInvariant();
    }

    private static async Task VerifyPreparedWorkAsync(
        ModImportResult prepared,
        string workDirectory,
        CancellationToken cancellationToken)
    {
        var expectedHash = prepared.Format.Equals("PCK", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant()
            : prepared.ExtractedScan?.Sha256;
        if (!Directory.Exists(workDirectory)
            || string.IsNullOrWhiteSpace(expectedHash)
            || !await RelayShieldService.HasUnchangedScanTargetAsync(
                workDirectory, expectedHash, cancellationToken))
        {
            throw new InvalidDataException(
                "Przygotowany katalog roboczy nie odpowiada zawartości sprawdzonej przez SHIELD.");
        }
    }

    private async Task<SafeFileHandle> PinVerifiedUpdateArchiveAsync(
        ModImportResult prepared,
        CancellationToken cancellationToken)
    {
        ModLibraryService.EnsureNoReparsePoints(warehouse.ModsDirectory, prepared.ArchivePath);
        var lease = File.OpenHandle(prepared.ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var actualHash = await CalculateSha256Async(prepared.ArchivePath, cancellationToken);
            if (string.IsNullOrWhiteSpace(prepared.ArchiveScan?.Sha256)
                || !actualHash.Equals(prepared.ArchiveScan.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "Zapisane archiwum aktualizacji nie odpowiada zawartości sprawdzonej przez SHIELD.");
            }
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static async Task WriteJsonAtomicallyAsync<T>(
        string destination,
        T value,
        CancellationToken cancellationToken)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, value, cancellationToken: cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporary, destination);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static bool IsSafeRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && !Path.IsPathRooted(path)
        && path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar])
            .All(segment => segment.Length > 0 && segment != "." && segment != "..");

    private static bool IsWithinDirectory(string directory, string path)
    {
        var root = Path.GetFullPath(directory);
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, fullPath);
        return !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static ModInstallRecoveryResult RecoveryResult(
        ModUpdateTransaction transaction,
        bool rollbackCompleted,
        string description) =>
        new()
        {
            TransactionId = transaction.Id,
            GameId = transaction.GameId,
            ModName = transaction.ModName,
            RollbackCompleted = rollbackCompleted,
            Description = description
        };

    private static bool IsSameModVersion(Mod current, Mod previous)
    {
        var currentVersion = current.Version ?? current.Identity?.Version;
        var previousVersion = previous.Version ?? previous.Identity?.Version;
        var sameVersion = string.Equals(
            currentVersion,
            previousVersion,
            StringComparison.OrdinalIgnoreCase);
        var sameArchive = !string.IsNullOrWhiteSpace(current.ArchivePath)
            && !string.IsNullOrWhiteSpace(previous.ArchivePath)
            && PathEquals(current.ArchivePath, previous.ArchivePath);
        return sameVersion && sameArchive;
    }

    private static ModPreviousVersionRestoreAvailability RestoreUnavailable(string diagnostic) =>
        new()
        {
            IsAvailable = false,
            Diagnostic = diagnostic
        };

    private static ModInstallRecoveryResult RestoreFailure(
        Guid gameId,
        Guid modId,
        string description) =>
        new()
        {
            TransactionId = Guid.Empty,
            GameId = gameId,
            ModName = modId.ToString("D"),
            RollbackCompleted = false,
            Description = description
        };

    private async Task<bool> MatchesSelectedSourceAsync(
        Game game,
        Mod mod,
        ModConnectSource source,
        ModUpdateNotification update,
        ModImportResult prepared,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source.PlatformGameId)
            || string.IsNullOrWhiteSpace(source.PlatformModId))
            return false;

        var input = new ConnectDetectionInput
        {
            GameId = game.Id,
            GameName = game.Name,
            ModId = mod.Id,
            ModName = mod.Name,
            ArchivePath = prepared.ArchivePath,
            ArchiveFileName = Path.GetFileName(prepared.ArchivePath),
            Identity = prepared.Identity,
            ExistingSource = null
        };
        var results = await connect.FindMatchesAsync(input, cancellationToken);
        var exact = results
            .Where(result => result.Platform == update.Platform
                && result.Status == ConnectPlatformOperationStatus.Succeeded
                && !result.IsStale)
            .SelectMany(result => result.Sources)
            .Where(candidate => candidate.Platform == source.Platform
                && candidate.Status == ConnectSourceStatus.Confirmed
                && candidate.GameId == game.Id
                && candidate.ModId == mod.Id
                && string.Equals(candidate.PlatformGameId, source.PlatformGameId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.PlatformModId, source.PlatformModId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(source.PackageId)
                    || string.Equals(candidate.PackageId, source.PackageId, StringComparison.OrdinalIgnoreCase))
                && string.Equals(candidate.DownloadedFileId, update.AvailableFileId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.InstalledVersion, update.AvailableVersion, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return exact.Length == 1;
    }

    private static bool HasNewRequiredDependencyFailure(
        IReadOnlyList<ModDependencyCheckRecord>? before,
        IReadOnlyList<ModDependencyCheckRecord> after)
    {
        var previous = (before ?? [])
            .SelectMany(record => record.Results
                .Where(IsConfirmedRequiredFailure)
                .Select(result => $"{record.SourceModId:D}|{DependencyKey(result)}"))
            .ToHashSet(StringComparer.Ordinal);
        return after
            .SelectMany(record => record.Results
                .Where(IsConfirmedRequiredFailure)
                .Select(result => $"{record.SourceModId:D}|{DependencyKey(result)}"))
            .Any(key => !previous.Contains(key));
    }

    private static bool IsConfirmedRequiredFailure(ModDependencyCheckResult result) =>
        result.Confidence == ModIdentityConfidence.Confirmed
        && (result.Kind is ModDependencyKind.Required
            or ModDependencyKind.LoaderVersion
            or ModDependencyKind.GameVersion)
        && (result.Status is ModDependencyCheckStatus.Missing
            or ModDependencyCheckStatus.Disabled
            or ModDependencyCheckStatus.VersionMismatch
            or ModDependencyCheckStatus.Conflict);

    private static string DependencyKey(ModDependencyCheckResult result) =>
        $"{result.Kind}|{result.Status}|{result.TargetKind}|{result.TargetIdentifier}|{result.RequiredVersion}|{result.Source}";

    private static bool HasNewConfirmedDeclaredConflict(
        IReadOnlyList<ModDependencyCheckRecord> before,
        IReadOnlyList<ModDependencyCheckRecord> after,
        IReadOnlyList<Mod> plannedMods,
        IReadOnlySet<Guid> uncertainModIds)
    {
        EnsureMatchingDependencySnapshots(before, after);
        var activeIds = plannedMods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .Select(mod => mod.Id)
            .ToHashSet();
        IEnumerable<(Guid First, Guid Second)> ConflictPairs(
            IReadOnlyList<ModDependencyCheckRecord> records) =>
            records.SelectMany(record => record.Results)
                .Where(result => result.Kind == ModDependencyKind.Incompatible
                    && result.Status == ModDependencyCheckStatus.Conflict
                    && result.Confidence == ModIdentityConfidence.Confirmed
                    && result.AnalysisStatus.IsConclusive()
                    && result.TargetModId.HasValue
                    && activeIds.Contains(result.DeclaringModId)
                    && activeIds.Contains(result.TargetModId.Value)
                    && result.DeclaringModId != result.TargetModId.Value
                    && !uncertainModIds.Contains(result.DeclaringModId)
                    && !uncertainModIds.Contains(result.TargetModId.Value))
                .Select(result => result.DeclaringModId.CompareTo(result.TargetModId!.Value) < 0
                    ? (result.DeclaringModId, result.TargetModId.Value)
                    : (result.TargetModId.Value, result.DeclaringModId));

        var previous = ConflictPairs(before).ToHashSet();
        return ConflictPairs(after).Any(pair => !previous.Contains(pair));
    }

    private static void EnsureMatchingDependencySnapshots(
        IReadOnlyList<ModDependencyCheckRecord> before,
        IReadOnlyList<ModDependencyCheckRecord> after)
    {
        var snapshot = before.FirstOrDefault()?.Snapshot;
        if (string.IsNullOrWhiteSpace(snapshot)
            || before.Count != after.Count
            || before.Any(record => record.Snapshot != snapshot)
            || after.Any(record => record.Snapshot != snapshot)
            || !before.Select(record => record.SourceModId).Order()
                .SequenceEqual(after.Select(record => record.SourceModId).Order()))
        {
            throw new InvalidOperationException(
                "Dane gry lub grafu zależności zmieniły się podczas preflight aktualizacji.");
        }
    }

    private static bool HasNewConfirmedConflict(
        ModConflictCheckRecord? before,
        ModConflictCheckRecord after)
    {
        var previous = (before?.Findings ?? [])
            .Where(IsConfirmedConflict)
            .Select(ConflictKey)
            .ToHashSet(StringComparer.Ordinal);
        return after.Findings
            .Where(IsConfirmedConflict)
            .Any(finding => !previous.Contains(ConflictKey(finding)));
    }

    private static string ConflictKey(ModConflictCheckFinding finding) =>
        $"{finding.State}|{finding.Source}|{finding.Reason}|{string.Join("|", finding.ModIds.Order())}|"
        + string.Join("|", finding.ProblemPaths.Order(StringComparer.OrdinalIgnoreCase));

    private static bool IsConfirmedConflict(ModConflictCheckFinding finding) =>
        finding.IsActiveConflict
        && finding.Confidence == ModConflictConfidence.High
        && finding.State is ModConflictState.FileConflict or ModConflictState.DeclaredConflict;

    private static IReadOnlyList<string> GetDependencyWarnings(
        IReadOnlyList<ModDependencyCheckRecord>? before,
        IReadOnlyList<ModDependencyCheckRecord> after)
    {
        var previous = (before ?? [])
            .SelectMany(record => record.Results
                .Where(result => result.IsProblem && !IsConfirmedRequiredFailure(result))
                .Select(result => $"{record.SourceModId:D}|{DependencyKey(result)}"))
            .ToHashSet(StringComparer.Ordinal);
        return after
            .SelectMany(record => record.Results
                .Where(result => result.IsProblem && !IsConfirmedRequiredFailure(result))
                .Where(result => !previous.Contains($"{record.SourceModId:D}|{DependencyKey(result)}"))
                .Select(result => $"Zależność moda {record.SourceModId}: {result.Reason}"))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<string> GetConflictWarnings(
        ModConflictCheckRecord? before,
        ModConflictCheckRecord after)
    {
        if (HasNewConfirmedConflict(before, after))
            throw new InvalidOperationException(
                "WALKI wykrył nowy, potwierdzony konflikt wymagający decyzji użytkownika.");

        var previous = (before?.Findings ?? [])
            .Where(finding => !IsConfirmedConflict(finding)
                && (finding.State is ModConflictState.PotentialConflict or ModConflictState.Unknown or ModConflictState.NotAnalyzed
                    || finding.Confidence is ModConflictConfidence.Unknown or ModConflictConfidence.Low or ModConflictConfidence.Medium
                    || finding.Scope != ModConflictScope.Current))
            .Select(ConflictKey)
            .ToHashSet(StringComparer.Ordinal);
        return after.Findings
            .Where(finding => !IsConfirmedConflict(finding)
                && (finding.State is ModConflictState.PotentialConflict or ModConflictState.Unknown or ModConflictState.NotAnalyzed
                    || finding.Confidence is ModConflictConfidence.Unknown or ModConflictConfidence.Low or ModConflictConfidence.Medium
                    || finding.Scope != ModConflictScope.Current))
            .Where(finding => !previous.Contains(ConflictKey(finding)))
            .Select(finding => $"Potencjalny konflikt: {finding.Reason}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool HasNewBlockingLoadOrderProblem(
        ModLoadOrderRecord before,
        ModLoadOrderRecord after)
    {
        var beforeBlocking = IsBlockingLoadOrderStatus(before.Status);
        if (IsBlockingLoadOrderStatus(after.Status) && !beforeBlocking)
            return true;
        var previous = before.Issues
            .Where(IsBlockingLoadOrderIssue)
            .Select(LoadOrderIssueKey)
            .ToHashSet(StringComparer.Ordinal);
        return after.Issues
            .Where(IsBlockingLoadOrderIssue)
            .Any(issue => !previous.Contains(LoadOrderIssueKey(issue)));
    }

    private static IReadOnlyList<string> GetNewLoadOrderWarnings(
        ModLoadOrderRecord before,
        ModLoadOrderRecord after)
    {
        var previous = before.Issues.Select(LoadOrderIssueKey).ToHashSet(StringComparer.Ordinal);
        var warnings = after.Issues
            .Where(issue => issue.Kind == ModLoadOrderIssueKind.CannotDetermine)
            .Where(issue => !previous.Contains(LoadOrderIssueKey(issue)))
            .Select(issue => $"SORT nie może potwierdzić kolejności: {issue.Reason}")
            .ToList();
        if (after.Status is ModLoadOrderStatus.Undetermined or ModLoadOrderStatus.Unsupported
            && before.Status != after.Status)
        {
            warnings.Add("SORT nie dysponuje wystarczającymi danymi do potwierdzenia kolejności ładowania.");
        }
        return warnings.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool IsBlockingLoadOrderStatus(ModLoadOrderStatus status) =>
        status is ModLoadOrderStatus.Invalid
            or ModLoadOrderStatus.Cyclic
            or ModLoadOrderStatus.Conflicting;

    private static bool IsBlockingLoadOrderIssue(ModLoadOrderIssue issue) =>
        issue.Kind is ModLoadOrderIssueKind.DependencyCycle
            or ModLoadOrderIssueKind.ConflictingRequirements
            or ModLoadOrderIssueKind.InvalidOrder;

    private static string LoadOrderIssueKey(ModLoadOrderIssue issue) =>
        $"{issue.Kind}|{string.Join("|", issue.ModIds.Order())}|{issue.Reason}";

    private static string FormatWarnings(IReadOnlyCollection<string> warnings) =>
        warnings.Count == 0
            ? string.Empty
            : Environment.NewLine + "Ostrzeżenia: " + string.Join(" ", warnings.Distinct(StringComparer.Ordinal));

    private static Mod WithInstallResult(Mod mod, ModImportResult result) =>
        mod with
        {
            Status = result.Status,
            CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
            BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
            DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
            DeploymentMethod = result.DeploymentMethod,
            ErrorMessage = result.ErrorMessage
        };

    private static bool IsConfirmedClean(RelayShieldScanResult? scan) =>
        scan is not null
        && scan.Status.Equals("CLEAN", StringComparison.OrdinalIgnoreCase)
        && scan.DetectedThreats.Count == 0
        && scan.ExitCode == 0;

    private static string GetArchiveExtension(
        ModConnectSource source,
        string fileId,
        string? currentArchivePath)
    {
        var remoteName = source.Files.FirstOrDefault(file =>
            file.Id.Equals(fileId, StringComparison.OrdinalIgnoreCase))?.Name;
        var extension = Path.GetExtension(remoteName);
        if (extension is not null && IsSupportedArchiveExtension(extension))
            return extension;
        extension = Path.GetExtension(currentArchivePath);
        return extension is not null && IsSupportedArchiveExtension(extension) ? extension : ".zip";
    }

    private static bool IsSupportedArchiveExtension(string? extension) =>
        extension is not null
        && new[] { ".zip", ".rar", ".7z", ".pck" }.Contains(extension, StringComparer.OrdinalIgnoreCase);

    private static string? ValidateOfficialPage(ModConnectSource source)
        => ConnectOfficialPageValidator.TryValidate(
            source.Platform, source.PlatformGameId, source.PlatformModId,
            source.PackageId, source.ModPageUrl, out var uri)
            ? uri?.ToString()
            : null;

    private static bool PathEquals(string first, string second) =>
        string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void Report(
        IProgress<ModUpdateApplyProgress>? progress,
        ModUpdateNotification update,
        ModUpdateApplyPhase phase,
        string message,
        double? value = null,
        ModUpdateShieldStatus shieldStatus = ModUpdateShieldStatus.Waiting) =>
        progress?.Report(new ModUpdateApplyProgress
        {
            GameId = update.GameId,
            ModId = update.ModId,
            Phase = phase,
            Message = message,
            Progress = value,
            ShieldStatus = shieldStatus
        });

    private static ModUpdateApplyResult Failure(ModUpdateNotification update, string message) =>
        new()
        {
            Succeeded = false,
            GameId = update.GameId,
            ModId = update.ModId,
            Message = message
        };
}
