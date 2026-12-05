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
    IModCompatibilityService? compatibility = null) : IBackgroundVerificationService
{
    public async Task<BackgroundVerificationRunResult> VerifyAsync(
        CancellationToken cancellationToken = default)
    {
        var issues = new List<BackgroundVerificationIssue>();
        var compatibilityResults = new Dictionary<Guid, ModCompatibilityRecord>();
        var storedGames = await games.GetAllAsync(cancellationToken);
        foreach (var game in storedGames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!operations.TryGetVerificationVersion(game.Id, out var version))
                continue;

            try
            {
                if (await runningGames.IsRunningAsync(game, cancellationToken)
                    || await safeScans.HasPendingRecoveryAsync(game.Id, cancellationToken)
                    || !operations.IsVerificationVersionCurrent(game.Id, version))
                {
                    continue;
                }

                var gameMods = await mods.GetByGameAsync(game.Id, cancellationToken);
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
                    cancellationToken);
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
                        cancellationToken);
                    var loadOrder = await loadOrders.GetAsync(game.Id, cancellationToken);
                    if (operations.IsVerificationVersionCurrent(game.Id, version))
                    {
                        var compatibilityRecord = await compatibility.EvaluateAsync(
                            game,
                            gameMods,
                            dependencyResults,
                            loadOrder,
                            staleIdentityModIds,
                            cancellationToken);
                        if (operations.IsVerificationVersionCurrent(game.Id, version))
                            compatibilityResults[game.Id] = compatibilityRecord;
                    }
                }

                var gameIssues = new List<BackgroundVerificationIssue>(identityIssues);
                gameIssues.AddRange(deploymentResult.Issues);
                gameIssues.AddRange(await backups.VerifyAsync(
                    game,
                    deploymentResult.RequiredBackupPaths,
                    cancellationToken));

                if (operations.IsVerificationVersionCurrent(game.Id, version))
                    issues.AddRange(gameIssues);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                await logger.WriteAsync(
                    "ERROR",
                    $"Background verification failed for game {game.Id}: {exception}",
                    cancellationToken);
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

        return new BackgroundVerificationRunResult
        {
            Issues = issues,
            CompatibilityResults = compatibilityResults
        };
    }
}
