using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class ModConfigurationService(
    IAppDataPaths paths,
    IGameRepository games,
    IModRepository mods,
    IModLibraryService library,
    IModShieldResults shieldResults,
    IRunningGameDetector runningGames,
    IGameOperationState gameOperations,
    ISafeScanService? safeScans = null,
    IModDependencyCheckService? dependencyChecks = null,
    IDependencyNotificationService? dependencyNotifications = null,
    IModLoadOrderService? loadOrders = null,
    IModCompatibilityService? compatibility = null,
    IOperationLogger? logger = null) : IModConfigurationService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> GameLocks = new();

    private sealed record AppliedChange(Mod Original, Mod Updated, bool WasActive);

    public async Task<ModConfigurationSnapshot> SaveAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        var gameLock = GameLocks.GetOrAdd(gameId, static _ => new SemaphoreSlim(1, 1));
        await gameLock.WaitAsync(cancellationToken);
        try
        {
            if (!gameOperations.TryBeginOperation(gameId, out var operation))
                throw new InvalidOperationException("Nie można zapisać konfiguracji podczas innej operacji na tej grze.");
            using var operationLease = operation;
            return await SaveSnapshotAsync(gameId, cancellationToken);
        }
        finally
        {
            gameLock.Release();
        }
    }

    public async Task<ModConfigurationSnapshot> SaveWithinOperationAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        if (!gameOperations.IsOperationInProgress(gameId))
            throw new InvalidOperationException("An active game operation is required to save its configuration snapshot.");

        var gameLock = GameLocks.GetOrAdd(gameId, static _ => new SemaphoreSlim(1, 1));
        await gameLock.WaitAsync(cancellationToken);
        try
        {
            if (!gameOperations.IsOperationInProgress(gameId))
                throw new InvalidOperationException("The game operation ended before its configuration snapshot was saved.");
            return await SaveSnapshotAsync(gameId, cancellationToken);
        }
        finally
        {
            gameLock.Release();
        }
    }

    private async Task<ModConfigurationSnapshot> SaveSnapshotAsync(
        Guid gameId,
        CancellationToken cancellationToken)
    {
        var game = await GetGameAsync(gameId, cancellationToken)
            ?? throw new KeyNotFoundException($"Nie znaleziono gry o identyfikatorze {gameId}.");
        var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
        var entries = new List<ModConfigurationEntry>(gameMods.Count);
        foreach (var mod in gameMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var archiveHash = !string.IsNullOrWhiteSpace(mod.ArchivePath) && File.Exists(mod.ArchivePath)
                ? await CalculateSha256Async(mod.ArchivePath, cancellationToken)
                : null;
            entries.Add(new ModConfigurationEntry
            {
                ModId = mod.Id,
                Version = mod.Version,
                IsActive = IsActive(mod),
                ArchiveSha256 = archiveHash
            });
        }

        var snapshot = new ModConfigurationSnapshot
        {
            Id = Guid.NewGuid(),
            GameId = game.Id,
            CreatedAt = DateTimeOffset.UtcNow,
            Mods = entries
        };
        var directory = GetGameDirectory(gameId);
        Directory.CreateDirectory(directory);
        var destination = GetSnapshotPath(gameId, snapshot.Id);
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
                await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporary, destination);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }

        return snapshot;
    }

    public async Task<IReadOnlyList<ModConfigurationSnapshot>> GetAllAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        var directory = GetGameDirectory(gameId);
        if (!Directory.Exists(directory))
            return [];

        var snapshots = new List<ModConfigurationSnapshot>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var stream = File.OpenRead(file);
            ModConfigurationSnapshot snapshot;
            try
            {
                snapshot = await JsonSerializer.DeserializeAsync<ModConfigurationSnapshot>(
                               stream, JsonOptions, cancellationToken)
                           ?? throw new InvalidDataException($"Pusty zapis konfiguracji: {file}");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"Nieprawidłowy zapis konfiguracji: {file}", exception);
            }
            ValidateSnapshot(snapshot, gameId);
            snapshots.Add(snapshot);
        }

        return snapshots.OrderByDescending(snapshot => snapshot.CreatedAt).ToArray();
    }

    public async Task<ModConfigurationRestoreResult> RestoreAsync(
        Guid gameId,
        Guid snapshotId,
        CancellationToken cancellationToken = default)
    {
        var gameLock = GameLocks.GetOrAdd(gameId, static _ => new SemaphoreSlim(1, 1));
        await gameLock.WaitAsync(cancellationToken);
        try
        {
            return await RestoreLockedAsync(gameId, snapshotId, cancellationToken);
        }
        finally
        {
            gameLock.Release();
        }
    }

    public async Task<ModConfigurationRestoreResult> RestoreWithinOperationAsync(
        Guid gameId,
        Guid snapshotId,
        CancellationToken cancellationToken = default)
    {
        if (!gameOperations.IsOperationInProgress(gameId))
            return Failed("An active game operation is required to restore its configuration snapshot.");

        var gameLock = GameLocks.GetOrAdd(gameId, static _ => new SemaphoreSlim(1, 1));
        await gameLock.WaitAsync(cancellationToken);
        try
        {
            if (!gameOperations.IsOperationInProgress(gameId))
                return Failed("The game operation ended before its configuration snapshot was restored.");
            return await RestoreLockedAsync(gameId, snapshotId, cancellationToken, operationAlreadyHeld: true);
        }
        finally
        {
            gameLock.Release();
        }
    }

    public async Task<ModConfigurationRestoreResult> ApplyAsync(
        Guid gameId,
        IReadOnlyDictionary<Guid, bool> desiredStates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(desiredStates);
        if (!gameOperations.TryBeginOperation(gameId, out var operation))
            return Failed("Nie można przełączyć BAG-a podczas innej operacji na tej grze.");
        using (operation)
            return await ApplyWithinOperationAsync(gameId, desiredStates, cancellationToken);
    }

    public async Task<ModConfigurationRestoreResult> ApplyWithinOperationAsync(
        Guid gameId,
        IReadOnlyDictionary<Guid, bool> desiredStates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(desiredStates);
        if (!gameOperations.IsOperationInProgress(gameId))
            return Failed("An active game operation is required to apply its configuration.");

        var gameLock = GameLocks.GetOrAdd(gameId, static _ => new SemaphoreSlim(1, 1));
        await gameLock.WaitAsync(cancellationToken);
        try
        {
            if (!gameOperations.IsOperationInProgress(gameId))
                return Failed("The game operation ended before its configuration was applied.");
            var game = await GetGameAsync(gameId, cancellationToken);
            if (game is null)
                return Failed($"Nie znaleziono gry o identyfikatorze {gameId}.");
            var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
            var entries = new List<ModConfigurationEntry>(gameMods.Count);
            foreach (var mod in gameMods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var archiveHash = !string.IsNullOrWhiteSpace(mod.ArchivePath) && File.Exists(mod.ArchivePath)
                    ? await CalculateSha256Async(mod.ArchivePath, cancellationToken)
                    : null;
                entries.Add(new ModConfigurationEntry
                {
                    ModId = mod.Id,
                    Version = mod.Version,
                    IsActive = desiredStates.TryGetValue(mod.Id, out var desired) && desired,
                    ArchiveSha256 = archiveHash
                });
            }

            var snapshot = new ModConfigurationSnapshot
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                CreatedAt = DateTimeOffset.UtcNow,
                Mods = entries
            };
            var directory = GetGameDirectory(gameId);
            Directory.CreateDirectory(directory);
            var destination = GetSnapshotPath(gameId, snapshot.Id);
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
                    await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
                File.Move(temporary, destination);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }

            return await RestoreLockedAsync(
                gameId,
                snapshot.Id,
                cancellationToken,
                operationAlreadyHeld: true);
        }
        finally
        {
            gameLock.Release();
        }
    }

    private async Task<ModConfigurationRestoreResult> RestoreLockedAsync(
        Guid gameId,
        Guid snapshotId,
        CancellationToken cancellationToken,
        bool operationAlreadyHeld = false)
    {
        var game = await GetGameAsync(gameId, cancellationToken);
        if (game is null)
            return Failed($"Nie znaleziono gry o identyfikatorze {gameId}.");
        if (await runningGames.IsRunningAsync(game, cancellationToken))
            return Failed("Zamknij uruchomioną grę przed przywróceniem konfiguracji.");
        if (safeScans is not null && await safeScans.HasPendingRecoveryAsync(gameId, cancellationToken))
            return Failed("Wyjaśnij odzyskiwanie Safe Scan przed przywróceniem konfiguracji.");

        IDisposable? operation = null;
        if (operationAlreadyHeld)
        {
            if (!gameOperations.IsOperationInProgress(gameId))
                return Failed("Operacja gry zakończyła się przed przywróceniem konfiguracji.");
        }
        else if (!gameOperations.TryBeginOperation(gameId, out operation))
        {
            return Failed("Nie można przywrócić konfiguracji podczas innej operacji na tej grze.");
        }
        using var operationLease = operation;

        var snapshotPath = GetSnapshotPath(gameId, snapshotId);
        if (!File.Exists(snapshotPath))
            return Failed($"Nie znaleziono zapisu konfiguracji {snapshotId} dla tej gry.");

        ModConfigurationSnapshot snapshot;
        try
        {
            await using var stream = File.OpenRead(snapshotPath);
            snapshot = await JsonSerializer.DeserializeAsync<ModConfigurationSnapshot>(
                           stream, JsonOptions, cancellationToken)
                       ?? throw new InvalidDataException("Zapis konfiguracji jest pusty.");
            ValidateSnapshot(snapshot, gameId);
            if (snapshot.Id != snapshotId)
                throw new InvalidDataException("Identyfikator zapisu nie odpowiada jego plikowi.");
        }
        catch (JsonException exception)
        {
            return Failed("Nie można odczytać zapisu konfiguracji: " + exception.Message);
        }
        catch (InvalidDataException exception)
        {
            return Failed(exception.Message);
        }

        var currentMods = await mods.GetByGameAsync(gameId, cancellationToken);
        var staleIdentityModIds = await RefreshIdentitiesAsync(game, currentMods, cancellationToken);
        currentMods = await mods.GetByGameAsync(gameId, cancellationToken);
        var deploymentState = await library.VerifyDeploymentStateAsync(game, currentMods, cancellationToken);
        if (deploymentState.Issues.Count > 0)
        {
            var issue = deploymentState.Issues[0];
            return Failed($"Nie można potwierdzić integralności wdrożeń: {issue.Description}");
        }

        var currentById = currentMods.ToDictionary(mod => mod.Id);
        var snapshotById = snapshot.Mods.ToDictionary(entry => entry.ModId);
        foreach (var entry in snapshot.Mods)
        {
            if (!currentById.TryGetValue(entry.ModId, out var mod))
                return Failed($"Mod {entry.ModId} z zapisu nie jest już dostępny w tej grze.");
            if (!string.Equals(mod.Version, entry.Version, StringComparison.Ordinal))
                return Failed($"Wersja moda „{mod.Name}” nie odpowiada wersji zapisanej w konfiguracji.");
            if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
                return Failed($"Brakuje archiwum moda „{mod.Name}” w trwałej bibliotece.");
            if (string.IsNullOrWhiteSpace(entry.ArchiveSha256))
                return Failed($"Zapis nie zawiera sumy kontrolnej moda „{mod.Name}”.");

            var actualHash = await CalculateSha256Async(mod.ArchivePath, cancellationToken);
            if (!string.Equals(entry.ArchiveSha256, actualHash, StringComparison.OrdinalIgnoreCase))
                return Failed($"Archiwum moda „{mod.Name}” zmieniło się od utworzenia zapisu.");
        }

        var desiredStates = currentMods.ToDictionary(
            mod => mod.Id,
            mod => snapshotById.TryGetValue(mod.Id, out var entry) && entry.IsActive);
        if (dependencyChecks is not null)
        {
            var plannedMods = currentMods
                .Select(mod => mod with
                {
                    Status = desiredStates[mod.Id] ? "AKTYWNY" : "WYŁĄCZONY"
                })
                .ToArray();
            IReadOnlyList<ModDependencyCheckRecord> plannedChecks;
            try
            {
                plannedChecks = await dependencyChecks.EvaluatePlannedAsync(
                    game,
                    currentMods,
                    plannedMods,
                    staleIdentityModIds,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return Failed("Nie można sprawdzić wymaganych zależności przed przywróceniem: "
                    + exception.Message);
            }

            var plannedBlockers = GetConfirmedActivationBlockers(plannedChecks, desiredStates);
            if (plannedBlockers.Count > 0)
            {
                var namesById = currentMods.ToDictionary(mod => mod.Id, mod => mod.Name);
                var reasons = plannedBlockers.Select(item =>
                    $"{namesById.GetValueOrDefault(item.SourceModId, item.SourceModId.ToString("D"))}: "
                    + $"{item.Result.TargetIdentifier ?? item.Result.Kind.ToString()} — {item.Result.Reason}");
                return Failed("Przywrócenie zablokowano przed zmianą plików. Wymagania nie są spełnione:"
                    + Environment.NewLine + string.Join(Environment.NewLine, reasons));
            }
        }

        var orderedMods = currentMods
            .OrderBy(mod => desiredStates[mod.Id]
                ? IsManagedLoader(mod) ? 0 : 1
                : IsManagedLoader(mod) ? 3 : 2)
            .ToArray();
        foreach (var mod in orderedMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsActive(mod) == desiredStates[mod.Id] && !snapshotById.ContainsKey(mod.Id))
                continue;

            var summary = await shieldResults.GetSummaryAsync(gameId, [mod], cancellationToken);
            if (summary.Clean != 1 || summary.Unverified != 0)
                return Failed($"SHIELD nie potwierdził aktualnego, czystego wyniku dla moda „{mod.Name}”.");
        }

        var applied = new List<AppliedChange>();
        try
        {
            foreach (var mod in orderedMods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wasActive = IsActive(mod);
                var shouldBeActive = desiredStates[mod.Id];
                if (wasActive == shouldBeActive)
                    continue;

                if (shouldBeActive)
                {
                    var entry = snapshotById[mod.Id];
                    var summary = await shieldResults.GetSummaryAsync(gameId, [mod], cancellationToken);
                    var currentHash = await CalculateSha256Async(mod.ArchivePath!, cancellationToken);
                    if (summary.Clean != 1 || summary.Unverified != 0
                        || !string.Equals(entry.ArchiveSha256, currentHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"SHIELD lub kontrola integralności nie potwierdziła moda „{mod.Name}” przed aktywacją.");
                }

                applied.Add(new AppliedChange(mod, mod, wasActive));
                var result = shouldBeActive
                    ? await library.InstallAsync(mod, game.InstallPath, cancellationToken: cancellationToken)
                    : await library.DisableAsync(mod, cancellationToken);
                var expectedStatus = shouldBeActive ? "AKTYWNY" : "WYŁĄCZONY";
                var updated = UpdateMod(mod, result);
                if (!string.Equals(result.Status, expectedStatus, StringComparison.OrdinalIgnoreCase))
                {
                    if (shouldBeActive && result.RollbackCompleted is not null)
                        applied.RemoveAt(applied.Count - 1);
                    else if (shouldBeActive)
                        applied[^1] = new AppliedChange(mod, updated, wasActive);
                    else
                    {
                        applied[^1] = new AppliedChange(mod, updated, wasActive);
                        await mods.UpsertAsync(updated, cancellationToken);
                    }
                    var error = result.ErrorMessage ?? $"Nie udało się zmienić stanu moda „{mod.Name}”.";
                    throw new ModConfigurationOperationException(error, result.RollbackCompleted);
                }

                applied[^1] = new AppliedChange(mod, updated, wasActive);
                await mods.UpsertAsync(updated, cancellationToken);
            }

            await SynchronizeAfterRestoreAsync(game, cancellationToken, enforceDependencies: true);
            return new ModConfigurationRestoreResult
            {
                Success = true,
                UpdatedMods = applied.Select(change => change.Updated).ToArray()
            };
        }
        catch (Exception exception)
        {
            var rollback = await RollbackAsync(applied, game);
            string? synchronizationError = null;
            try
            {
                await SynchronizeAfterRestoreAsync(
                    game,
                    CancellationToken.None,
                    enforceDependencies: false);
            }
            catch (Exception synchronizationException)
            {
                synchronizationError = synchronizationException.Message;
            }
            var internalRollbackCompleted = exception is not ModConfigurationOperationException operationFailure
                                           || operationFailure.RollbackCompleted != false;
            var rollbackCompleted = rollback.Completed && internalRollbackCompleted;
            if (exception is OperationCanceledException && rollbackCompleted)
                throw;

            var errorMessage = exception is ModConfigurationOperationException operationException
                ? operationException.Message
                : $"Przywracanie konfiguracji nie powiodło się: {exception.Message}";
            if (!rollbackCompleted)
            {
                var details = rollback.Errors.Count > 0
                    ? string.Join("; ", rollback.Errors)
                    : "Wewnętrzna transakcja zgłosiła niepełne przywrócenie.";
                errorMessage += " ROLLBACK nie został ukończony: " + details;
            }
            if (!string.IsNullOrWhiteSpace(synchronizationError))
                errorMessage += " Nie udało się odświeżyć systemów po ROLLBACK: " + synchronizationError;

            return new ModConfigurationRestoreResult
            {
                Success = false,
                RollbackCompleted = rollbackCompleted,
                ErrorMessage = errorMessage,
                UpdatedMods = rollback.UpdatedMods
            };
        }
    }

    private async Task<(bool Completed, IReadOnlyList<string> Errors, IReadOnlyList<Mod> UpdatedMods)>
        RollbackAsync(IReadOnlyList<AppliedChange> applied, Game game)
    {
        var errors = new List<string>();
        var restoredMods = new List<Mod>();
        foreach (var change in applied.Reverse())
        {
            try
            {
                var result = change.WasActive
                    ? await library.InstallAsync(
                        change.Updated,
                        game.InstallPath,
                        cancellationToken: CancellationToken.None)
                    : await library.DisableAsync(change.Updated, CancellationToken.None);
                var expectedStatus = change.WasActive ? "AKTYWNY" : "WYŁĄCZONY";
                if (!string.Equals(result.Status, expectedStatus, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{change.Original.Name}: {result.ErrorMessage ?? result.Status}");
                    var uncertain = UpdateMod(change.Updated, result);
                    await mods.UpsertAsync(uncertain, CancellationToken.None);
                    restoredMods.Add(uncertain);
                    continue;
                }

                var restored = UpdateMod(change.Original, result);
                await mods.UpsertAsync(restored, CancellationToken.None);
                restoredMods.Add(restored);
            }
            catch (Exception exception)
            {
                errors.Add($"{change.Original.Name}: {exception.Message}");
            }
        }

        return (errors.Count == 0, errors, restoredMods);
    }

    private async Task<HashSet<Guid>> RefreshIdentitiesAsync(
        Game game,
        IReadOnlyList<Mod> gameMods,
        CancellationToken cancellationToken)
    {
        var stale = new HashSet<Guid>();
        foreach (var mod in gameMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (library.IsIdentityCurrent(mod))
                continue;

            try
            {
                var identity = await library.AnalyzeIdentityAsync(game, mod, cancellationToken);
                var refreshed = mod with { Identity = identity };
                await mods.UpsertAsync(refreshed, cancellationToken);
                if (!library.IsIdentityCurrent(refreshed))
                    stale.Add(mod.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                stale.Add(mod.Id);
                if (logger is not null)
                {
                    await logger.WriteAsync(
                        "ERROR",
                        $"Mod identity analysis failed during configuration restore for mod {mod.Id} in game {game.Id}: {exception}",
                        cancellationToken);
                }
            }
        }

        return stale;
    }

    private async Task SynchronizeAfterRestoreAsync(
        Game game,
        CancellationToken cancellationToken,
        bool enforceDependencies)
    {
        if (dependencyChecks is null)
            return;

        var gameMods = await mods.GetByGameAsync(game.Id, cancellationToken);
        var staleIdentityModIds = await RefreshIdentitiesAsync(game, gameMods, cancellationToken);
        gameMods = await mods.GetByGameAsync(game.Id, cancellationToken);
        var deployment = await library.VerifyDeploymentStateAsync(game, gameMods, cancellationToken);
        var records = await dependencyChecks.CheckAsync(
            game,
            gameMods,
            deployment,
            staleIdentityModIds,
            cancellationToken);
        var desiredStates = gameMods.ToDictionary(mod => mod.Id, IsActive);
        var blockers = GetConfirmedActivationBlockers(records, desiredStates);
        if (enforceDependencies && blockers.Count > 0)
        {
            var reasons = blockers.Select(item =>
                $"{item.SourceModId:D}: {item.Result.TargetIdentifier ?? item.Result.Kind.ToString()} — "
                + item.Result.Reason);
            throw new InvalidOperationException(
                "Po wdrożeniu nie zostały spełnione wymagane zależności:"
                + Environment.NewLine + string.Join(Environment.NewLine, reasons));
        }

        if (dependencyNotifications is not null)
            await dependencyNotifications.SynchronizeAsync(game, gameMods, records, cancellationToken);

        if (compatibility is not null)
        {
            var loadOrder = loadOrders is null
                ? null
                : await loadOrders.GetAsync(game.Id, cancellationToken);
            await compatibility.RefreshAsync(
                game,
                gameMods,
                records,
                loadOrder,
                staleIdentityModIds,
                conflictCheck: null,
                cancellationToken: cancellationToken);
        }
    }

    private static IReadOnlyList<(Guid SourceModId, ModDependencyCheckResult Result)>
        GetConfirmedActivationBlockers(
            IReadOnlyList<ModDependencyCheckRecord> records,
            IReadOnlyDictionary<Guid, bool> desiredStates) =>
        records
            .Where(record => desiredStates.TryGetValue(record.SourceModId, out var isActive) && isActive)
            .SelectMany(record => record.Results
                .Where(result => result.IsProblem
                    && result.Confidence == ModIdentityConfidence.Confirmed
                    && (result.Kind is ModDependencyKind.Required
                        or ModDependencyKind.LoaderVersion
                        or ModDependencyKind.GameVersion)
                    && (result.Status is ModDependencyCheckStatus.Missing
                        or ModDependencyCheckStatus.Disabled
                        or ModDependencyCheckStatus.VersionMismatch))
                .Select(result => (SourceModId: record.SourceModId, Result: result)))
            .ToArray();

    private async Task<Game?> GetGameAsync(Guid gameId, CancellationToken cancellationToken) =>
        (await games.GetAllAsync(cancellationToken))
        .FirstOrDefault(game => game.Id == gameId);

    private string GetGameDirectory(Guid gameId) =>
        Path.Combine(paths.RestoreDirectory, gameId.ToString("N"));

    private string GetSnapshotPath(Guid gameId, Guid snapshotId) =>
        Path.Combine(GetGameDirectory(gameId), snapshotId.ToString("N") + ".json");

    private static bool IsActive(Mod mod) =>
        mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase);

    private static bool IsManagedLoader(Mod mod) =>
        mod.ModType.StartsWith("Relay Managed Loader:", StringComparison.OrdinalIgnoreCase);

    private static Mod UpdateMod(Mod mod, ModImportResult result) =>
        mod with
        {
            Status = result.Status,
            CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
            BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
            DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
            DeploymentMethod = result.DeploymentMethod,
            ErrorMessage = result.ErrorMessage
        };

    private static void ValidateSnapshot(ModConfigurationSnapshot snapshot, Guid gameId)
    {
        if (snapshot.GameId != gameId || snapshot.Id == Guid.Empty || snapshot.CreatedAt == default)
            throw new InvalidDataException("Zapis konfiguracji nie należy do tej gry lub ma nieprawidłowe metadane.");
        if (snapshot.Mods is null || snapshot.Mods.Any(entry => entry is null || entry.ModId == Guid.Empty)
            || snapshot.Mods.Select(entry => entry.ModId).Distinct().Count() != snapshot.Mods.Count)
            throw new InvalidDataException("Zapis konfiguracji zawiera nieprawidłowe identyfikatory modów.");
    }

    private static async Task<string> CalculateSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static ModConfigurationRestoreResult Failed(string message) =>
        new() { Success = false, ErrorMessage = message };

    private sealed class ModConfigurationOperationException(
        string message,
        bool? rollbackCompleted) : InvalidOperationException(message)
    {
        public bool? RollbackCompleted { get; } = rollbackCompleted;
    }
}
