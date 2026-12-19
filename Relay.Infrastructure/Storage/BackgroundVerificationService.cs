using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class BackgroundVerificationService(
    IGameRepository games,
    IModRepository mods,
    IModLibraryService library,
    IGameBackupService backups,
    ISafeScanService safeScans,
    IRunningGameDetector runningGames,
    IGameOperationState operations,
    IOperationLogger logger,
    IModDependencyCheckService? dependencyChecks = null,
    IModLoadOrderService? loadOrders = null,
    IModCompatibilityService? compatibility = null,
    IModWarehouseService? modWarehouse = null,
    IBagRepository? bags = null,
    IModShieldResults? shieldResults = null,
    IDiagnosticsService? diagnostics = null) : IBackgroundVerificationService
{
    public async Task<BackgroundVerificationRunResult> VerifyAsync(
        CancellationToken cancellationToken = default)
    {
        var issues = new List<BackgroundVerificationIssue>();
        var diagnosticEvents = new List<DiagnosticEvent>();
        var compatibilityResults = new Dictionary<Guid, ModCompatibilityRecord>();
        var runStartedAt = DateTimeOffset.UtcNow;
        var runTimer = System.Diagnostics.Stopwatch.StartNew();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var storedGames = await games.GetAllAsync(cancellationToken);
        foreach (var game in storedGames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!operations.TryBeginVerification(game.Id, cancellationToken, out var verification))
                continue;
            using var verificationLease = verification!;
            var version = verificationLease.Version;
            var gameToken = verificationLease.CancellationToken;
            try
            {
                if (await runningGames.IsRunningAsync(game, gameToken)
                    || await safeScans.HasPendingRecoveryAsync(game.Id, gameToken)
                    || !operations.IsVerificationVersionCurrent(game.Id, version))
                {
                    continue;
                }

                var gameMods = await mods.GetByGameAsync(game.Id, gameToken);
                IReadOnlyList<ModDependencyCheckRecord> currentDependencyResults = [];
                ModLoadOrderRecord? currentLoadOrder = null;
                IReadOnlyList<BackgroundVerificationIssue> archiveIssues = modWarehouse is null
                    ? []
                    : await modWarehouse.VerifyArchivesAsync(game, gameMods, gameToken);
                var identityIssues = gameMods
                    .Where(mod => !ModIdentityAnalyzer.IsCurrent(mod.Identity, mod))
                    .Select(mod => new BackgroundVerificationIssue
                    {
                        GameId = game.Id,
                        GameName = game.Name,
                        ModId = mod.Id,
                        ModName = mod.Name,
                        Code = "ModIdentityAnalysisRequired",
                        Path = mod.ArchivePath ?? game.InstallPath,
                        Description = "Metadane tożsamości moda są nieaktualne lub nie istnieją; ponowna analiza jest wymagana podczas CHECK."
                    })
                    .ToArray();
                var deploymentResult = await library.VerifyDeploymentStateAsync(
                    game,
                    gameMods,
                    gameToken);
                if (dependencyChecks is not null
                    && loadOrders is not null
                    && compatibility is not null)
                {
                    var staleIdentityModIds = identityIssues
                        .Where(issue => issue.ModId.HasValue)
                        .Select(issue => issue.ModId!.Value)
                        .ToHashSet();
                    var dependencyResults = await dependencyChecks.EvaluateAsync(
                        game,
                        gameMods,
                        deploymentResult,
                        staleIdentityModIds,
                        gameToken);
                    var loadOrder = await loadOrders.GetAsync(game.Id, gameToken);
                    currentDependencyResults = dependencyResults;
                    currentLoadOrder = loadOrder;
                    if (operations.IsVerificationVersionCurrent(game.Id, version))
                    {
                        var compatibilityRecord = await compatibility.EvaluateAsync(
                            game,
                            gameMods,
                            dependencyResults,
                            loadOrder,
                            staleIdentityModIds,
                            conflictCheck: null,
                            cancellationToken: gameToken);
                        if (operations.IsVerificationVersionCurrent(game.Id, version))
                            compatibilityResults[game.Id] = compatibilityRecord;
                    }
                }

                var gameIssues = new List<BackgroundVerificationIssue>(identityIssues);
                gameIssues.AddRange(deploymentResult.Issues);
                gameIssues.AddRange(await backups.VerifyAsync(
                    game,
                    deploymentResult.RequiredBackupPaths,
                    gameToken));
                if (modWarehouse is not null)
                    gameIssues.AddRange(archiveIssues);
                if (bags is not null)
                {
                    var gameBags = await bags.GetByGameAsync(game.Id, gameToken);
                    foreach (var bag in gameBags)
                    {
                        foreach (var entry in bag.Mods)
                        {
                            var mod = gameMods.FirstOrDefault(candidate => candidate.Id == entry.ModId);
                            if (entry.State is BagModState.Missing or BagModState.Removed)
                            {
                                gameIssues.Add(new BackgroundVerificationIssue
                                {
                                    GameId = game.Id,
                                    GameName = game.Name,
                                    BagId = bag.Id,
                                    BagName = bag.Name,
                                    ModId = entry.ModId,
                                    ModName = entry.SavedName,
                                    Code = "BagModMissing",
                                    Path = mod?.ArchivePath ?? game.InstallPath,
                                    Description = $"BAG „{bag.Name}” zawiera niedostępny lub usunięty mod „{entry.SavedName}”."
                                });
                            }
                            else if (entry.State == BagModState.Updated)
                            {
                                gameIssues.Add(new BackgroundVerificationIssue
                                {
                                    GameId = game.Id,
                                    GameName = game.Name,
                                    BagId = bag.Id,
                                    BagName = bag.Name,
                                    ModId = entry.ModId,
                                    ModName = entry.SavedName,
                                    Code = "BagModUpdated",
                                    Path = mod?.ArchivePath ?? game.InstallPath,
                                    Description = $"BAG „{bag.Name}” zapisuje inną wersję lub archiwum moda „{entry.SavedName}”."
                                });
                            }
                        }

                        if (bag.IsActive)
                        {
                            var mismatch = bag.Mods.Any(entry =>
                            {
                                var mod = gameMods.FirstOrDefault(candidate => candidate.Id == entry.ModId);
                                return mod is not null
                                    && string.Equals(mod.Status, "AKTYWNY", StringComparison.OrdinalIgnoreCase) != entry.IsActive;
                            });
                            if (mismatch)
                            {
                                gameIssues.Add(new BackgroundVerificationIssue
                                {
                                    GameId = game.Id,
                                    GameName = game.Name,
                                    BagId = bag.Id,
                                    BagName = bag.Name,
                                    Code = "BagActiveMismatch",
                                    Path = game.InstallPath,
                                    Description = $"Aktywny BAG „{bag.Name}” nie zgadza się z rzeczywistą aktywnością modów."
                                });
                            }

                            if (shieldResults is not null)
                            {
                                var activeIds = bag.Mods
                                    .Where(entry => entry.IsActive)
                                    .Select(entry => entry.ModId)
                                    .ToHashSet();
                                var activeMods = gameMods
                                    .Where(mod => activeIds.Contains(mod.Id))
                                    .ToArray();
                                var shieldSummary = await shieldResults.GetSummaryAsync(
                                    game.Id,
                                    activeMods,
                                    gameToken);
                                if (shieldSummary.Clean != shieldSummary.Total || shieldSummary.Unverified != 0)
                                {
                                    gameIssues.Add(new BackgroundVerificationIssue
                                    {
                                        GameId = game.Id,
                                        GameName = game.Name,
                                        BagId = bag.Id,
                                        BagName = bag.Name,
                                        Code = "BagShieldProblem",
                                        Path = game.InstallPath,
                                        Description = $"BAG „{bag.Name}” zawiera mody bez aktualnego czystego wyniku SHIELD."
                                    });
                                }
                            }
                        }
                    }
                }

                if (operations.IsVerificationVersionCurrent(game.Id, version))
                    issues.AddRange(gameIssues);
                else
                    compatibilityResults.Remove(game.Id);

                if (diagnostics is not null && operations.IsVerificationVersionCurrent(game.Id, version))
                {
                    var scan = await diagnostics.AnalyzeGameLogsAsync(
                        game,
                        gameMods,
                        currentDependencyResults,
                        conflicts: null,
                        currentLoadOrder,
                        gameToken);
                    diagnosticEvents.AddRange(scan.Events);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (gameToken.IsCancellationRequested)
            {
                compatibilityResults.Remove(game.Id);
                await logger.WriteAsync("INFO", $"Background verification yielded to a user operation for game {game.Id}.", cancellationToken);
            }
            catch (Exception exception)
            {
                compatibilityResults.Remove(game.Id);
                await logger.WriteAsync(
                    "ERROR",
                    $"Background verification failed for game {game.Id}: {exception}",
                    cancellationToken);
                if (diagnostics is not null)
                {
                    try
                    {
                        diagnosticEvents.Add(await diagnostics.RecordEventAsync(new DiagnosticEvent
                        {
                            Id = string.Empty,
                            Kind = DiagnosticProblemKind.BackgroundVerificationFailure,
                            GameId = game.Id,
                            GameName = game.Name,
                            Source = "Background Verification",
                            WhatHappened = "Nie udało się dokończyć weryfikacji gry.",
                            Cause = $"{exception.GetType().Name}: {exception.Message}",
                            Confidence = DiagnosticCauseConfidence.Confirmed,
                            Consequences = "Wynik tej rundy dla gry jest niekompletny; nie wykonano automatycznej naprawy.",
                            PossibleSolutions = ["Sprawdź szczegóły techniczne i ponów weryfikację, gdy operacja gry nie będzie zajęta."],
                            TechnicalDetails = exception.ToString()
                        }, cancellationToken));
                    }
                    catch (Exception diagnosticsException)
                    {
                        await logger.WriteAsync(
                            "ERROR",
                            $"Could not persist background verification diagnostic for game {game.Id}: {diagnosticsException}",
                            cancellationToken);
                    }
                }
                if (operations.IsVerificationVersionCurrent(game.Id, version))
                {
                    issues.Add(new BackgroundVerificationIssue
                    {
                        GameId = game.Id,
                        GameName = game.Name,
                        Code = "BackgroundVerificationFailed",
                        Path = game.InstallPath,
                        Description = $"Nie udało się zweryfikować gry: {exception.Message}"
                    });
                }
            }
        }

        runTimer.Stop();
        var cpuAfter = process.TotalProcessorTime;
        if (diagnostics is not null)
        {
            try
            {
                await diagnostics.RecordPerformanceAsync(new DiagnosticsPerformanceSample
                {
                    Operation = "BackgroundVerification",
                    Stage = "Run",
                    StartedAt = runStartedAt,
                    DurationMilliseconds = runTimer.Elapsed.TotalMilliseconds,
                    ProcessCpuMilliseconds = Math.Max(0, (long)(cpuAfter - cpuBefore).TotalMilliseconds),
                    WorkingSetBytes = process.WorkingSet64
                }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                await logger.WriteAsync(
                    "ERROR",
                    $"Failed to persist background verification performance sample: {exception}",
                    CancellationToken.None);
            }
        }

        return new BackgroundVerificationRunResult
        {
            Issues = issues,
            Diagnostics = diagnosticEvents.DistinctBy(item => item.Id).ToArray(),
            CompatibilityResults = compatibilityResults
        };
    }
}
