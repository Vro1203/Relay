using System.Security.Cryptography;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class BagService(
    IBagRepository bags,
    IModRepository mods,
    IModLoadOrderRepository? loadOrders = null,
    IModConfigurationService? configuration = null,
    IGameRepository? games = null,
    IModShieldResults? shieldResults = null,
    IRelayShieldService? relayShield = null,
    IModLibraryService? library = null,
    IModDependencyCheckService? dependencyChecks = null,
    IModConflictCheckService? conflictChecks = null,
    IModLoadOrderService? loadOrderService = null,
    IModCompatibilityService? compatibilityService = null,
    IGameOperationState? gameOperations = null) : IBagService
{
    public Task<IReadOnlyList<Bag>> GetByGameAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        return bags.GetByGameAsync(gameId, cancellationToken);
    }

    public async Task<Bag> CreateAsync(
        Guid gameId,
        string name,
        IReadOnlyCollection<Guid>? modIds = null,
        CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
        var selectedIds = modIds is null
            ? gameMods.Select(mod => mod.Id).ToHashSet()
            : modIds.ToHashSet();
        ValidateSelection(gameId, gameMods, selectedIds);

        var entries = await CaptureEntriesAsync(gameId, gameMods, selectedIds, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var bag = new Bag
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            Name = name.Trim(),
            IsActive = false,
            Mods = entries,
            CreatedAt = now,
            ModifiedAt = now
        };
        return await bags.UpsertAsync(bag, cancellationToken);
    }

    public async Task<Bag> UpdateAsync(
        Guid bagId,
        IReadOnlyCollection<Guid> modIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modIds);
        var bag = await bags.GetAsync(bagId, cancellationToken)
            ?? throw new KeyNotFoundException($"Nie znaleziono BAG-a o identyfikatorze {bagId}.");
        if (bag.IsActive)
            throw new InvalidOperationException("Bezpiecznie dezaktywuj aktywny BAG przed jego edycją.");
        var gameMods = await mods.GetByGameAsync(bag.GameId, cancellationToken);
        var selectedIds = modIds.ToHashSet();
        ValidateSelection(bag.GameId, gameMods, selectedIds);
        var entries = await CaptureEntriesAsync(
            bag.GameId,
            gameMods,
            selectedIds,
            cancellationToken);
        var updated = bag with
        {
            Mods = entries,
            ModifiedAt = DateTimeOffset.UtcNow
        };
        return await bags.UpsertAsync(updated, cancellationToken);
    }

    public async Task<Bag> CreateAsync(
        Guid gameId,
        string name,
        IReadOnlyCollection<BagModSelection> selections,
        CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(selections);
        var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
        var selectedIds = GetSelectionIds(selections);
        ValidateSelection(gameId, gameMods, selectedIds);

        var entries = await CaptureEntriesAsync(
            gameId,
            gameMods,
            selections,
            cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var bag = new Bag
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            Name = name.Trim(),
            IsActive = false,
            Mods = entries,
            CreatedAt = now,
            ModifiedAt = now
        };
        return await bags.UpsertAsync(bag, cancellationToken);
    }

    public Task<Bag> UpdateAsync(
        Guid bagId,
        IReadOnlyCollection<BagModSelection> selections,
        CancellationToken cancellationToken = default)
        => UpdateSelectionsAsync(bagId, null, selections, cancellationToken);

    public Task<Bag> UpdateAsync(
        Guid bagId,
        string name,
        IReadOnlyCollection<BagModSelection> selections,
        CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        return UpdateSelectionsAsync(bagId, name.Trim(), selections, cancellationToken);
    }

    private async Task<Bag> UpdateSelectionsAsync(
        Guid bagId,
        string? name,
        IReadOnlyCollection<BagModSelection> selections,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selections);
        var bag = await bags.GetAsync(bagId, cancellationToken)
            ?? throw new KeyNotFoundException($"Nie znaleziono BAG-a o identyfikatorze {bagId}.");
        if (bag.IsActive)
            throw new InvalidOperationException("Bezpiecznie dezaktywuj aktywny BAG przed jego edycją.");
        var gameMods = await mods.GetByGameAsync(bag.GameId, cancellationToken);
        var selectedIds = GetSelectionIds(selections);
        var knownIds = gameMods.Select(mod => mod.Id).ToHashSet();
        var removedEntries = bag.Mods
            .Where(entry => !knownIds.Contains(entry.ModId))
            .ToDictionary(entry => entry.ModId);
        ValidateSelection(bag.GameId, gameMods, selectedIds.Except(removedEntries.Keys).ToHashSet());
        var entries = (await CaptureEntriesAsync(
            bag.GameId,
            gameMods,
            selections,
            cancellationToken)).ToList();
        foreach (var selection in selections)
        {
            if (removedEntries.TryGetValue(selection.ModId, out var removed))
                entries.Add(removed with { IsActive = selection.IsActive, State = BagModState.Removed });
        }
        var updated = bag with
        {
            Name = name ?? bag.Name,
            Mods = entries,
            ModifiedAt = DateTimeOffset.UtcNow
        };
        return await bags.UpsertAsync(updated, cancellationToken);
    }

    public async Task<Bag> RenameAsync(
        Guid bagId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        var bag = await bags.GetAsync(bagId, cancellationToken)
            ?? throw new KeyNotFoundException($"Nie znaleziono BAG-a o identyfikatorze {bagId}.");
        if (bag.IsActive)
            throw new InvalidOperationException("Bezpiecznie dezaktywuj aktywny BAG przed zmianą nazwy.");
        var updated = bag with
        {
            Name = name.Trim(),
            ModifiedAt = DateTimeOffset.UtcNow
        };
        return await bags.UpsertAsync(updated, cancellationToken);
    }

    public async Task<bool> DeleteAsync(
        Guid bagId,
        CancellationToken cancellationToken = default)
    {
        var bag = await bags.GetAsync(bagId, cancellationToken);
        if (bag is { IsActive: true })
            throw new InvalidOperationException("Bezpiecznie dezaktywuj aktywny BAG przed jego usunięciem.");
        return await bags.DeleteAsync(bagId, cancellationToken);
    }

    public Task SetActiveAsync(
        Guid gameId,
        Guid? bagId,
        CancellationToken cancellationToken = default)
    {
        return bags.SetActiveAsync(gameId, bagId, cancellationToken);
    }

    public async Task<BagActivationResult> ActivateAsync(
        Guid gameId,
        Guid bagId,
        CancellationToken cancellationToken = default)
    {
        if (gameOperations is null)
            return OperationGateUnavailable();
        if (!gameOperations.TryBeginOperation(gameId, out var operation))
            return OperationBlocked();
        using var operationLease = operation;

        var preflight = await PreflightAsync(gameId, bagId, cancellationToken);
        if (!preflight.Success)
            return preflight;

        var bag = await bags.GetAsync(bagId, cancellationToken)
            ?? throw new KeyNotFoundException($"Nie znaleziono BAG-a o identyfikatorze {bagId}.");
        if (bag.GameId != gameId)
            throw new InvalidOperationException("BAG nie należy do wskazanej gry.");

        var blocked = bag.Mods
            .Where(entry => entry.State is BagModState.Missing or BagModState.Removed or BagModState.Updated)
            .Select(entry => entry.SavedName)
            .ToArray();
        if (blocked.Length > 0)
        {
            return new BagActivationResult
            {
                Success = false,
                ErrorMessage = "Aktywacja zablokowana. Niedostępne, usunięte lub zmienione mody: "
                    + string.Join(", ", blocked)
            };
        }

        var state = await bags.GetSwitchStateAsync(gameId, cancellationToken);
        var previousSnapshotId = state?.PreviousSnapshotId;
        if (configuration is null)
            return new BagActivationResult
            {
                Success = false,
                ErrorMessage = "Nie można przełączyć BAG-a: usługa konfiguracji modów jest niedostępna."
            };
        if (state?.ActiveBagId is null)
        {
            if ((await bags.GetByGameAsync(gameId, cancellationToken)).Any(candidate => candidate.IsActive))
            {
                return new BagActivationResult
                {
                    Success = false,
                    ErrorMessage = "Aktywny BAG nie ma zapisanego stanu przełączenia; przywracanie wymaga sprawdzenia."
                };
            }
            var snapshot = await configuration.SaveWithinOperationAsync(gameId, cancellationToken);
            previousSnapshotId = snapshot.Id;
        }

        var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
        var desiredByModId = bag.Mods
            .Where(entry => entry.State == BagModState.Available)
            .ToDictionary(entry => entry.ModId, entry => entry.IsActive);
        var desiredStates = gameMods.ToDictionary(
            mod => mod.Id,
            mod => desiredByModId.TryGetValue(mod.Id, out var isActive) && isActive);

        if (previousSnapshotId is null)
        {
            return new BagActivationResult
            {
                Success = false,
                ErrorMessage = "Brakuje zapisu konfiguracji sprzed aktywacji BAG-a."
            };
        }

        var restore = await configuration.ApplyWithinOperationAsync(gameId, desiredStates, cancellationToken);
        if (!restore.Success)
        {
            return new BagActivationResult
            {
                Success = false,
                RollbackCompleted = restore.RollbackCompleted,
                ErrorMessage = restore.ErrorMessage
            };
        }

        try
        {
            await bags.SetActiveStateAsync(gameId, bagId, previousSnapshotId, cancellationToken);
        }
        catch (Exception exception)
        {
            var rollbackCompleted = true;
            if (state?.ActiveBagId is Guid previousBagId)
            {
                var previousBag = await bags.GetAsync(previousBagId, CancellationToken.None);
                if (previousBag is not null && configuration is not null)
                {
                    var rollbackMods = await mods.GetByGameAsync(gameId, CancellationToken.None);
                    var previousStates = previousBag.Mods.ToDictionary(
                        entry => entry.ModId,
                        entry => entry.IsActive);
                    var rollbackStates = rollbackMods.ToDictionary(
                        mod => mod.Id,
                        mod => previousStates.TryGetValue(mod.Id, out var active) && active);
                    rollbackCompleted = (await configuration.ApplyWithinOperationAsync(
                        gameId,
                        rollbackStates,
                        CancellationToken.None)).Success;
                }
            }
            else if (previousSnapshotId is Guid originalSnapshotId
                     && configuration is not null)
            {
                rollbackCompleted = (await configuration.RestoreAsync(
                    gameId,
                    originalSnapshotId,
                    CancellationToken.None)).Success;
            }
            return new BagActivationResult
            {
                Success = false,
                RollbackCompleted = rollbackCompleted,
                ErrorMessage = $"Nie udało się atomowo zapisać stanu BAG-a: {exception.Message}"
            };
        }
        return new BagActivationResult { Success = true, ActiveBagId = bagId, Issues = preflight.Issues };
    }

    public async Task<BagActivationResult> DeactivateAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        if (gameOperations is null)
            return OperationGateUnavailable();
        if (!gameOperations.TryBeginOperation(gameId, out var operation))
            return OperationBlocked();
        using var operationLease = operation;

        var state = await bags.GetSwitchStateAsync(gameId, cancellationToken);
        if (state?.ActiveBagId is null)
        {
            if ((await bags.GetByGameAsync(gameId, cancellationToken)).Any(candidate => candidate.IsActive))
                return new BagActivationResult
                {
                    Success = false,
                    ErrorMessage = "Aktywny BAG nie ma zapisanego stanu przełączenia; przywracanie wymaga sprawdzenia."
                };
            await bags.SetActiveStateAsync(gameId, null, null, cancellationToken);
            return new BagActivationResult { Success = true, ActiveBagId = null };
        }
        if (configuration is null || state.PreviousSnapshotId is not Guid snapshotId)
        {
            return new BagActivationResult
            {
                Success = false,
                ErrorMessage = "Nie można przywrócić stanu sprzed aktywacji BAG-a: brak usługi konfiguracji lub zapisu."
            };
        }
        var restore = await configuration.RestoreWithinOperationAsync(gameId, snapshotId, cancellationToken);
        if (!restore.Success)
        {
            return new BagActivationResult
            {
                Success = false,
                RollbackCompleted = restore.RollbackCompleted,
                ErrorMessage = restore.ErrorMessage
            };
        }
        try
        {
            await bags.SetActiveStateAsync(gameId, null, null, cancellationToken);
        }
        catch (Exception exception)
        {
            var rollbackCompleted = true;
            var activeBag = await bags.GetAsync(state.ActiveBagId.Value, CancellationToken.None);
            if (activeBag is not null && configuration is not null)
            {
                var gameMods = await mods.GetByGameAsync(gameId, CancellationToken.None);
                var activeStates = activeBag.Mods.ToDictionary(
                    entry => entry.ModId,
                    entry => entry.IsActive);
                var desiredStates = gameMods.ToDictionary(
                    mod => mod.Id,
                    mod => activeStates.TryGetValue(mod.Id, out var active) && active);
                rollbackCompleted = (await configuration.ApplyWithinOperationAsync(
                    gameId,
                    desiredStates,
                    CancellationToken.None)).Success;
            }
            return new BagActivationResult
            {
                Success = false,
                RollbackCompleted = rollbackCompleted,
                ErrorMessage = $"Nie udało się atomowo zapisać dezaktywacji BAG-a: {exception.Message}"
            };
        }
        return new BagActivationResult { Success = true, ActiveBagId = null };
    }

    private static BagActivationResult OperationGateUnavailable() => new()
    {
        Success = false,
        ErrorMessage = "Nie można przełączyć BAG-a: brakuje bramki operacji gry."
    };

    private static BagActivationResult OperationBlocked() => new()
    {
        Success = false,
        ErrorMessage = "Nie można przełączyć BAG-a podczas innej operacji na tej grze."
    };

    public async Task<BagActivationResult> PreflightAsync(
            Guid gameId,
            Guid bagId,
            CancellationToken cancellationToken = default)
        {
            var bag = await bags.GetAsync(bagId, cancellationToken)
                ?? throw new KeyNotFoundException($"Nie znaleziono BAG-a o identyfikatorze {bagId}.");
            if (bag.GameId != gameId)
                throw new InvalidOperationException("BAG nie należy do wskazanej gry.");

            var issues = new List<BagProtectionIssue>();
            var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
            var currentById = gameMods.ToDictionary(mod => mod.Id);
            var desiredById = bag.Mods.ToDictionary(entry => entry.ModId, entry => entry.IsActive);

            foreach (var entry in bag.Mods)
            {
                if (!currentById.TryGetValue(entry.ModId, out var mod))
                {
                    issues.Add(new BagProtectionIssue
                    {
                        Kind = BagProtectionIssueKind.Missing,
                        IsBlocking = true,
                        ModIds = [entry.ModId],
                        Message = $"Mod „{entry.SavedName}” jest usunięty z biblioteki.",
                        RecommendedAction = "Przywróć mod lub usuń go z konfiguracji BAG-a."
                    });
                    continue;
                }
                if (entry.State is BagModState.Missing or BagModState.Removed)
                {
                    issues.Add(new BagProtectionIssue
                    {
                        Kind = BagProtectionIssueKind.Missing,
                        IsBlocking = true,
                        ModIds = [mod.Id],
                        Message = $"Brakuje archiwum moda „{mod.Name}” lub mod został usunięty.",
                        RecommendedAction = "Przywróć trwałe archiwum moda przed aktywacją."
                    });
                }
                if (!string.Equals(mod.Version, entry.SavedVersion, StringComparison.Ordinal))
                {
                    issues.Add(new BagProtectionIssue
                    {
                        Kind = BagProtectionIssueKind.Version,
                        IsBlocking = true,
                        ModIds = [mod.Id],
                        Message = $"Wersja moda „{mod.Name}” ({mod.Version ?? "nieznana"}) nie odpowiada zapisanej ({entry.SavedVersion ?? "nieznana"}).",
                        RecommendedAction = "Zaktualizuj zapis BAG-a dopiero po potwierdzonych testach."
                    });
                }
                if (entry.ArchiveSha256 is not null
                    && !string.IsNullOrWhiteSpace(mod.ArchivePath)
                    && File.Exists(mod.ArchivePath))
                {
                    var hash = await CalculateSha256Async(mod.ArchivePath, cancellationToken);
                    if (!string.Equals(entry.ArchiveSha256, hash, StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new BagProtectionIssue
                        {
                            Kind = BagProtectionIssueKind.Integrity,
                            IsBlocking = true,
                            ModIds = [mod.Id],
                            Message = $"Archiwum moda „{mod.Name}” zmieniło się od zapisania BAG-a.",
                            RecommendedAction = "Przywróć archiwum lub ponownie przejrzyj konfigurację BAG-a."
                        });
                    }
                }
            }

            var plannedMods = gameMods
                .Select(mod => mod with
                {
                    Status = desiredById.TryGetValue(mod.Id, out var active) && active
                        ? "AKTYWNY"
                        : "WYŁĄCZONY"
                })
                .ToArray();

            var activePlanned = plannedMods
                .Where(mod => string.Equals(mod.Status, "AKTYWNY", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (shieldResults is not null && relayShield is not null)
            {
                foreach (var mod in activePlanned)
                {
                    if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
                        continue;
                    var summary = await shieldResults.GetSummaryAsync(gameId, [mod], cancellationToken);
                    if (summary.Clean != 1 || summary.Unverified != 0 || summary.Threats != 0)
                    {
                        await shieldResults.InvalidateAsync(mod, cancellationToken);
                        var archiveScan = await relayShield.ScanAsync(
                            mod.ArchivePath,
                            cancellationToken,
                            gameId,
                            mod.Id);
                        RelayShieldScanResult? workScan = null;
                        var workPath = ModLibraryService.GetWorkDirectory(mod.ArchivePath, ModLibraryService.IsManagedLoaderMod(mod));
                        if (string.Equals(archiveScan.Status, "CLEAN", StringComparison.OrdinalIgnoreCase)
                            && Directory.Exists(workPath)
                            && Directory.EnumerateFiles(workPath, "*", SearchOption.AllDirectories).Any())
                        {
                            workScan = await relayShield.ScanAsync(workPath, cancellationToken, gameId, mod.Id);
                        }
                        await shieldResults.RecordAsync(mod, archiveScan, workScan, cancellationToken);
                        var clean = string.Equals(archiveScan.Status, "CLEAN", StringComparison.OrdinalIgnoreCase)
                            && (workScan is null
                                || string.Equals(workScan.Status, "CLEAN", StringComparison.OrdinalIgnoreCase))
                            && archiveScan.ExitCode == 0
                            && archiveScan.ThreatCount == 0
                            && archiveScan.DetectedThreats.Count == 0
                            && !archiveScan.WasQuarantined
                            && (workScan is null || (workScan.ExitCode == 0
                                && workScan.ThreatCount == 0
                                && workScan.DetectedThreats.Count == 0
                                && !workScan.WasQuarantined));
                        if (!clean)
                        {
                            issues.Add(new BagProtectionIssue
                            {
                                Kind = BagProtectionIssueKind.Shield,
                                IsBlocking = true,
                                ModIds = [mod.Id],
                                Message = $"SHIELD nie potwierdził czystego wyniku dla moda „{mod.Name}”.",
                                RecommendedAction = "Usuń zagrożenie lub przywróć zweryfikowane archiwum."
                            });
                        }
                    }
                }
            }

            var game = games is null
                ? null
                : (await games.GetAllAsync(cancellationToken)).SingleOrDefault(candidate => candidate.Id == gameId);
            if (game is not null)
            {
                if (library is not null)
                {
                    var deployment = await library.VerifyDeploymentStateAsync(game, gameMods, cancellationToken);
                    if (deployment.Issues.Count > 0)
                    {
                        foreach (var issue in deployment.Issues)
                        {
                            issues.Add(new BagProtectionIssue
                            {
                                Kind = BagProtectionIssueKind.Integrity,
                                IsBlocking = true,
                                Message = $"Problem wdrożenia: {issue.Description}",
                                RecommendedAction = "Wykonaj SAFE recovery lub przywróć integralność wdrożeń."
                            });
                        }
                    }
                }

                if (dependencyChecks is not null)
                {
                    IReadOnlyList<ModDependencyCheckRecord> records;
                    try
                    {
                        var stale = new HashSet<Guid>();
                        if (library is not null)
                        {
                            foreach (var mod in gameMods)
                                if (!library.IsIdentityCurrent(mod))
                                    stale.Add(mod.Id);
                        }
                        records = await dependencyChecks.EvaluatePlannedAsync(
                            game,
                            gameMods,
                            plannedMods,
                            stale,
                            cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        issues.Add(new BagProtectionIssue
                        {
                            Kind = BagProtectionIssueKind.Dependency,
                            IsBlocking = true,
                            Message = "Nie udało się przeprowadzić kontroli zależności: " + exception.Message,
                            RecommendedAction = "Uruchom ponownie CHECK i przywróć aktualne dane tożsamości."
                        });
                        records = [];
                    }

                    foreach (var record in records)
                    {
                        foreach (var result in record.Results.Where(item => item.IsProblem))
                        {
                            var blocking = result.Status is ModDependencyCheckStatus.Missing
                                or ModDependencyCheckStatus.Disabled
                                or ModDependencyCheckStatus.VersionMismatch
                                or ModDependencyCheckStatus.Conflict;
                            var targetName = result.TargetIdentifier ?? result.TargetKind.ToString();
                            issues.Add(new BagProtectionIssue
                            {
                                Kind = BagProtectionIssueKind.Dependency,
                                IsBlocking = blocking,
                                ModIds = [record.SourceModId],
                                Message = $"Zależność moda źródłowego: {targetName} — {result.Reason}",
                                RecommendedAction = blocking
                                    ? "Włącz wymagany mod, napraw wersję lub usuń konflikt z konfiguracji."
                                    : "Sprawdź opcjonalną lub niepewną zależność przed aktywacją."
                            });
                        }
                    }
                }

                if (conflictChecks is not null)
                {
                    var conflict = await conflictChecks.CheckAsync(game, plannedMods, cancellationToken);
                    foreach (var finding in conflict.Findings.Where(item => item.IsActiveConflict))
                    {
                        var blocking = conflict.Status == ModConflictCheckStatus.Confirmed
                            && finding.State is ModConflictState.FileConflict
                                or ModConflictState.DeclaredConflict;
                        issues.Add(new BagProtectionIssue
                        {
                            Kind = BagProtectionIssueKind.Conflict,
                            IsBlocking = blocking,
                            ModIds = finding.ModIds,
                            Message = finding.Reason,
                            RecommendedAction = blocking
                                ? "Wyłącz jeden z konfliktujących modów albo wybierz rozwiązanie SMART RECOMMENDATION."
                                : "Potencjalny konflikt wymaga przeglądu, ale nie blokuje operacji automatycznie."
                        });
                    }
                }

                if (loadOrderService is not null)
                {
                    var stale = library is null
                        ? new HashSet<Guid>()
                        : gameMods
                            .Where(mod => !library.IsIdentityCurrent(mod))
                            .Select(mod => mod.Id)
                            .ToHashSet();
                    var loadOrder = await loadOrderService.EvaluatePlannedAsync(
                        game,
                        plannedMods,
                        cancellationToken,
                        stale);
                    if (loadOrder is { Status: ModLoadOrderStatus.Invalid or ModLoadOrderStatus.Cyclic or ModLoadOrderStatus.Conflicting })
                    {
                        issues.Add(new BagProtectionIssue
                        {
                            Kind = BagProtectionIssueKind.LoadOrder,
                            IsBlocking = true,
                            Message = "Docelowa kolejność ładowania zawiera problem wymagający korekty.",
                            RecommendedAction = "Użyj SORT i sprawdź proponowaną kolejność przed aktywacją."
                        });
                    }
                }

                if (compatibilityService is not null)
                {
                    try
                    {
                        var stale = library is null
                            ? new HashSet<Guid>()
                            : gameMods
                                .Where(mod => !library.IsIdentityCurrent(mod))
                                .Select(mod => mod.Id)
                                .ToHashSet();
                        var compatibility = await compatibilityService.EvaluateAsync(
                            game,
                            gameMods,
                            null,
                            null,
                            stale,
                            null,
                            cancellationToken);
                        if (compatibility.State == ModCompatibilityState.Incompatible)
                        {
                            issues.Add(new BagProtectionIssue
                            {
                                Kind = BagProtectionIssueKind.Compatibility,
                                IsBlocking = true,
                                Message = "Weryfikacja kompatybilności ocenia docelową konfigurację jako niekompatybilną.",
                                RecommendedAction = "Usuń z BAG-a konfliktujące mody albo uruchom ponownie MECHANIZM/CHECK."
                            });
                        }
                        else if (compatibility.State == ModCompatibilityState.Warning)
                        {
                            issues.Add(new BagProtectionIssue
                            {
                                Kind = BagProtectionIssueKind.Compatibility,
                                IsBlocking = false,
                                Message = "MECHANIZM wykrył ostrzeżenia kompatybilności w docelowym zestawie.",
                                RecommendedAction = "Przejrzyj znaczenie ostrzeżeń przed potwierdzeniem aktywacji."
                            });
                        }
                    }
                    catch (Exception exception)
                    {
                        issues.Add(new BagProtectionIssue
                        {
                            Kind = BagProtectionIssueKind.Compatibility,
                            IsBlocking = true,
                            Message = "Nie udało się potwierdzić kompatybilności docelowej konfiguracji: " + exception.Message,
                            RecommendedAction = "Uruchom ponownie MECHANIZM/CHECK przed aktywacją."
                        });
                    }
                }
            }

            var blockers = issues.Where(issue => issue.IsBlocking).ToArray();
            if (blockers.Length > 0)
            {
                return new BagActivationResult
                {
                    Success = false,
                    ErrorMessage = "Aktywacja BAG-a zablokowana przez ochronę:" + Environment.NewLine
                        + string.Join(Environment.NewLine, blockers.Select(issue => "- " + issue.Message)),
                    Issues = issues
                };
            }
            return new BagActivationResult
            {
                Success = true,
                Issues = issues
            };
    }
    private async Task<IReadOnlyList<BagModEntry>> CaptureEntriesAsync(
        Guid gameId,
        IReadOnlyList<Mod> gameMods,
        HashSet<Guid> selectedIds,
        CancellationToken cancellationToken)
    {
        var loadOrder = loadOrders is null
            ? null
            : await loadOrders.GetAsync(gameId, cancellationToken);
        var indexes = loadOrder?.PredictedModIds
            .Select((modId, index) => (modId, index))
            .ToDictionary(item => item.modId, item => item.index);

        var entries = new List<BagModEntry>();
        foreach (var mod in gameMods.Where(mod => selectedIds.Contains(mod.Id)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = !string.IsNullOrWhiteSpace(mod.ArchivePath) && File.Exists(mod.ArchivePath)
                ? await CalculateSha256Async(mod.ArchivePath, cancellationToken)
                : null;
            entries.Add(new BagModEntry
            {
                ModId = mod.Id,
                SavedName = mod.Name,
                SavedVersion = mod.Version,
                IsActive = IsActive(mod),
                LoadOrder = indexes is null
                    ? null
                    : indexes.TryGetValue(mod.Id, out var loadIndex)
                        ? loadIndex + 1
                        : null,
                ArchiveSha256 = hash,
                State = string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath)
                    ? BagModState.Missing
                    : BagModState.Available
            });
        }
        return entries;
    }

    private async Task<IReadOnlyList<BagModEntry>> CaptureEntriesAsync(
        Guid gameId,
        IReadOnlyList<Mod> gameMods,
        IReadOnlyCollection<BagModSelection> selections,
        CancellationToken cancellationToken)
    {
        var loadOrder = loadOrders is null
            ? null
            : await loadOrders.GetAsync(gameId, cancellationToken);
        var indexes = loadOrder?.PredictedModIds
            .Select((modId, index) => (modId, index))
            .ToDictionary(item => item.modId, item => item.index);
        var activeByModId = selections.ToDictionary(
            selection => selection.ModId,
            selection => selection.IsActive);

        var entries = new List<BagModEntry>();
        foreach (var mod in gameMods.Where(mod => activeByModId.ContainsKey(mod.Id)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = !string.IsNullOrWhiteSpace(mod.ArchivePath) && File.Exists(mod.ArchivePath)
                ? await CalculateSha256Async(mod.ArchivePath, cancellationToken)
                : null;
            entries.Add(new BagModEntry
            {
                ModId = mod.Id,
                SavedName = mod.Name,
                SavedVersion = mod.Version,
                IsActive = activeByModId[mod.Id],
                LoadOrder = indexes is null
                    ? null
                    : indexes.TryGetValue(mod.Id, out var loadIndex)
                        ? loadIndex + 1
                        : null,
                ArchiveSha256 = hash,
                State = string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath)
                    ? BagModState.Missing
                    : BagModState.Available
            });
        }
        return entries;
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Nazwa BAG-a nie może być pusta.", nameof(name));
        if (name.Trim().Length > 100)
            throw new ArgumentException("Nazwa BAG-a może mieć maksymalnie 100 znaków.", nameof(name));
    }

    private static HashSet<Guid> GetSelectionIds(IReadOnlyCollection<BagModSelection> selections)
    {
        var ids = selections.Select(selection => selection.ModId).ToHashSet();
        if (ids.Count != selections.Count)
            throw new ArgumentException("Mod może występować w BAG-u tylko raz.", nameof(selections));
        return ids;
    }

    private static void ValidateSelection(
        Guid gameId,
        IReadOnlyList<Mod> gameMods,
        HashSet<Guid> selectedIds)
    {
        var knownIds = gameMods.Select(mod => mod.Id).ToHashSet();
        var unknownIds = selectedIds.Where(modId => !knownIds.Contains(modId)).ToArray();
        if (unknownIds.Length > 0)
            throw new InvalidOperationException(
                $"Wybrane mody nie należą do gry {gameId:D}: {string.Join(", ", unknownIds)}");
    }

    private static bool IsActive(Mod mod)
    {
        return string.Equals(mod.Status, "AKTYWNY", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> CalculateSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }
}
