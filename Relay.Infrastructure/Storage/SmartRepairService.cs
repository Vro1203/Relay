using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class SmartRepairService(
    AppDataPaths paths,
    IGameRepository games,
    IModRepository mods,
    IModLibraryService library,
    IModWarehouseService warehouse,
    IRelayShieldService shield,
    IRunningGameDetector running,
    IGameOperationState operations,
    IDiagnosticsService diagnostics,
    IModConfigurationService? configuration = null,
    IOperationLogger? logger = null) : ISmartRepairService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<SmartRepairPlan> PlanAsync(
        DiagnosticEvent diagnostic,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var game = diagnostic.GameId is { } gameId
            ? (await games.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == gameId)
            : null;
        var mod = await FindModAsync(diagnostic, cancellationToken);

        if (diagnostic.Confidence == DiagnosticCauseConfidence.Unknown
            && diagnostic.Kind is not DiagnosticProblemKind.CorruptFile
            && diagnostic.Kind is not DiagnosticProblemKind.MissingFile)
        {
            return ManualPlan(diagnostic, game, mod,
                "Przyczyna nie została potwierdzona dostępnymi dowodami.");
        }

        if (mod is not null && game is not null
            && diagnostic.Kind is DiagnosticProblemKind.CorruptFile
                or DiagnosticProblemKind.MissingFile)
        {
            if (diagnostic.Confidence != DiagnosticCauseConfidence.Confirmed)
            {
                return ManualPlan(diagnostic, game, mod,
                    "Przyczyna nie została potwierdzona wystarczającymi dowodami.");
            }
            var archiveExists = !string.IsNullOrWhiteSpace(mod.ArchivePath) && File.Exists(mod.ArchivePath);
            var hardlinkIssue = ContainsHardlinkEvidence(diagnostic);
            var kind = hardlinkIssue
                ? SmartRepairKind.RepairHardlink
                : diagnostic.Kind == DiagnosticProblemKind.CorruptFile
                    ? SmartRepairKind.RestoreModArchive
                    : SmartRepairKind.RedeployMod;
            var recoveryAvailable = await HasVerifiedWarehouseCopyAsync(game, mod, cancellationToken);
            if (!recoveryAvailable)
            {
                return ManualPlan(diagnostic, game, mod,
                    "Nie znaleziono sprawdzanej kopii STORAGE z pasującą sumą SHA-256.");
            }

            return new SmartRepairPlan
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                GameName = game.Name,
                ModId = mod.Id,
                ModName = mod.Name,
                DiagnosticId = diagnostic.Id,
                Kind = kind,
                Status = SmartRepairStatus.Ready,
                Reason = diagnostic.Cause,
                Consequences = $"Naprawa może zastąpić archiwum lub wdrożone pliki moda „{mod.Name}”.",
                ChangedPaths = GetChangedPaths(mod, game),
                ProtectionSteps =
                [
                    "Ponowna weryfikacja bieżącego problemu.",
                    "Skan SHIELD zweryfikowanego archiwum i zawartości.",
                    "Zapisanie kopii bieżącego archiwum przed zastąpieniem.",
                    "Korzystanie z istniejącego wdrożenia, FILE REGISTRY i ROLLBACK.",
                    "Ponowna weryfikacja SHA-256 i stanu wdrożenia."
                ],
                PossibleSolutions = kind == SmartRepairKind.RestoreModArchive
                    ? ["Odtwórz archiwum z sprawdzonego STORAGE i ponownie wdroż aktywny mod."]
                    : ["Ponownie wdroż mod z bieżącego, skanowanego archiwum STORAGE."],
                CanRollback = archiveExists
            };
        }

        if (diagnostic.Kind is DiagnosticProblemKind.LoaderFailure
            or DiagnosticProblemKind.PluginLoadFailure)
        {
            return ManualPlan(diagnostic, game, mod,
                "Naprawa loadera nie może zostać wykonana bez potwierdzonych plików i zgodnej wersji.");
        }

        return ManualPlan(diagnostic, game, mod,
            "Brak wystarczających dowodów lub zweryfikowanych plików do bezpiecznej naprawy.");
    }

    private static bool ContainsHardlinkEvidence(DiagnosticEvent diagnostic) =>
        (diagnostic.Cause + " " + diagnostic.TechnicalDetails)
            .Contains("hardlink", StringComparison.OrdinalIgnoreCase);

    public async Task<SmartRepairResult> ApplyAsync(
        SmartRepairPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Status != SmartRepairStatus.Ready
            || plan.Kind is SmartRepairKind.None or SmartRepairKind.ManualAction)
        {
            var blocked = new SmartRepairResult
            {
                PlanId = plan.Id,
                Status = SmartRepairStatus.Blocked,
                Completed = false,
                Description = "Naprawa nie jest dostępna bez potwierdzonych dowodów i zweryfikowanych plików.",
                VerifiedPaths = []
            };
            await SaveHistoryAsync(plan, blocked, cancellationToken);
            return blocked;
        }

        var currentDiagnostic = (await diagnostics.GetActiveEventsAsync(cancellationToken))
            .FirstOrDefault(item => item.Id.Equals(plan.DiagnosticId, StringComparison.OrdinalIgnoreCase));
        if (currentDiagnostic is null)
            return await FailAsync(plan,
                "Zdarzenie DIAGNOSTICS nie jest już aktywne lub zostało już rozwiązane.",
                cancellationToken);
        if (currentDiagnostic.GameId != plan.GameId)
            return await FailAsync(plan, "Zdarzenie zostało powiązane z inną grą.", cancellationToken);
        if (currentDiagnostic.Confidence != DiagnosticCauseConfidence.Confirmed)
            return await FailAsync(plan,
                "Bieżące dowody DIAGNOSTICS nie potwierdzają już przyczyny naprawy.",
                cancellationToken);
        if (!string.Equals(currentDiagnostic.Cause, plan.Reason, StringComparison.Ordinal))
            return await FailAsync(plan,
                "Bieżąca przyczyna DIAGNOSTICS różni się od dowodów użytych do przygotowania naprawy.",
                cancellationToken);
        var expectedKind = currentDiagnostic.Kind is DiagnosticProblemKind.MissingFile
            or DiagnosticProblemKind.CorruptFile
            ? ContainsHardlinkEvidence(currentDiagnostic)
                ? SmartRepairKind.RepairHardlink
                : currentDiagnostic.Kind == DiagnosticProblemKind.CorruptFile
                    ? SmartRepairKind.RestoreModArchive
                    : SmartRepairKind.RedeployMod
            : SmartRepairKind.None;
        if (expectedKind == SmartRepairKind.None || plan.Kind != expectedKind)
            return await FailAsync(plan,
                "Bieżący typ zdarzenia nie uzasadnia zaplanowanej naprawy.",
                cancellationToken);
        if (currentDiagnostic.ModIds.Count > 1)
            return await FailAsync(plan,
                "Zdarzenie wskazuje więcej niż jeden mod; automatyczna naprawa wymaga unikalnego przypisania.",
                cancellationToken);
        if (currentDiagnostic.ModIds.Count == 1
            && plan.ModId != currentDiagnostic.ModIds[0])
        {
            return await FailAsync(plan, "Zdarzenie nie dotyczy już zaplanowanego moda.", cancellationToken);
        }
        if (currentDiagnostic.ModIds.Count == 0 && currentDiagnostic.ModNames.Count != 1)
            return await FailAsync(plan,
                "Zdarzenie nie zawiera unikalnej nazwy moda do ponownej walidacji.",
                cancellationToken);

        var game = (await games.GetAllAsync(cancellationToken))
            .FirstOrDefault(item => item.Id == plan.GameId);
        if (game is null)
            return await FailAsync(plan, "Nie znaleziono bieżącego rekordu gry.", cancellationToken);
        if (await running.IsRunningAsync(game, cancellationToken))
            return await FailAsync(plan, "Gra jest uruchomiona. Naprawa została zablokowana.", cancellationToken);
        if (!operations.TryBeginOperation(game.Id, out var operation))
            return await FailAsync(plan, "W toku jest równoległa operacja modyfikująca pliki gry.", cancellationToken);
        using (operation)
        {
            var currentMods = await mods.GetByGameAsync(game.Id, cancellationToken);
            Mod? mod = null;
            if (plan.ModId is { } modId)
            {
                mod = currentMods.FirstOrDefault(item => item.Id == modId);
            }
            if (mod is null)
                return await FailAsync(plan, "Nie znaleziono bieżącego moda objętego naprawą.", cancellationToken);
            if (currentDiagnostic.ModIds.Count == 0)
            {
                var name = currentDiagnostic.ModNames[0];
                var nameMatches = currentMods.Where(item =>
                    item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (nameMatches.Length != 1 || nameMatches[0].Id != mod.Id)
                    return await FailAsync(plan,
                        "Nazwa moda wskazuje zero lub kilka rekordów; automatyczna naprawa została zablokowana.",
                        cancellationToken);
            }
            if (!await warehouse.VerifyRecoveryCopyAsync(game, mod, cancellationToken))
                return await FailAsync(plan,
                    "Zweryfikowana kopia STORAGE nie jest już dostępna lub została zmieniona.",
                    cancellationToken);

            Guid? snapshotId = null;
            if (configuration is not null)
            {
                var snapshot = await configuration.SaveWithinOperationAsync(game.Id, cancellationToken);
                snapshotId = snapshot.Id;
            }

            var beforeArchive = await TryCopyArchiveBackupAsync(game, mod, cancellationToken);
            if (!string.IsNullOrWhiteSpace(mod.ArchivePath)
                && File.Exists(mod.ArchivePath)
                && beforeArchive is null)
            {
                return await FailAsync(plan,
                    "Nie udało się utworzyć i zweryfikować kopii archiwum przed naprawą.",
                    cancellationToken);
            }
            string? beforeArchiveHash = null;
            if (beforeArchive is not null)
            {
                beforeArchiveHash = await HashFileAsync(beforeArchive, cancellationToken);
            }
            var keepRecoveryCopy = false;
            string? repairedArchiveHash = null;
            try
            {
                await warehouse.RestoreArchiveAsync(game, mod, cancellationToken);
                if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
                    throw new FileNotFoundException("Odtworzone archiwum moda nie jest dostępne.", mod.ArchivePath);
                repairedArchiveHash = await HashFileAsync(mod.ArchivePath, cancellationToken);

                var archiveScan = await shield.ScanAsync(mod.ArchivePath, cancellationToken,
                    game.Id, mod.Id);
                if (!string.Equals(archiveScan.Status, "CLEAN", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"SHIELD nie potwierdził czystego archiwum: {archiveScan.Status}");

                IReadOnlyList<string> verifiedPaths = [mod.ArchivePath];
                if (plan.Kind is SmartRepairKind.RedeployMod or SmartRepairKind.RepairHardlink
                    || mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                {
                    var installResult = await library.InstallAndVerifyAsync(
                        mod,
                        game.InstallPath,
                        async verificationToken =>
                        {
                            var verification = await library.VerifyDeploymentStateAsync(
                                game,
                                await mods.GetByGameAsync(game.Id, verificationToken),
                                verificationToken);
                            var repairIssues = verification.Issues
                                .Where(issue => issue.ModId is null || issue.ModId == mod.Id)
                                .ToArray();
                            if (repairIssues.Length > 0)
                                throw new InvalidOperationException(
                                    $"Naprawa nie przeszła ponownej weryfikacji: "
                                    + string.Join("; ", repairIssues.Select(issue => issue.Description)));
                        },
                        cancellationToken);
                    if (!string.Equals(installResult.Status, "AKTYWNY", StringComparison.OrdinalIgnoreCase)
                        && !installResult.Status.Contains("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            string.IsNullOrWhiteSpace(installResult.ErrorMessage)
                                ? "Ponowne wdrożenie moda nie zwróciło potwierdznego stanu."
                                : installResult.ErrorMessage);
                    }

                    verifiedPaths = [mod.ArchivePath, .. installResult.CopiedFiles];
                }

                var result = new SmartRepairResult
                {
                    PlanId = plan.Id,
                    Status = SmartRepairStatus.Completed,
                    Completed = true,
                    Description = "Naprawa zakończyła się; SHIELD i weryfikacja wdrożenia potwierdziły wynik.",
                    VerifiedPaths = verifiedPaths
                };
                await SaveHistoryAsync(plan, result, cancellationToken);
                if (diagnostics is not null)
                    await diagnostics.ResolveAsync(plan.DiagnosticId, CancellationToken.None);
                return result;
            }
            catch (Exception exception)
            {
                var reverted = new List<string>();
                var rollbackCompleted = true;
                if (beforeArchive is not null)
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(beforeArchive))
                            throw new FileNotFoundException(
                                "Brakuje zachowanej kopii archiwum do rollbacku.",
                                beforeArchive);

                        var expectedHash = beforeArchiveHash;
                        if (expectedHash is null)
                            throw new InvalidDataException("Nie zapisano sumy kontrolnej kopii archiwum.");

                        var currentArchiveHash = File.Exists(mod.ArchivePath)
                            ? await HashFileAsync(mod.ArchivePath, CancellationToken.None)
                            : null;
                        if (currentArchiveHash is not null
                            && currentArchiveHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                        {
                            reverted.Add(mod.ArchivePath);
                        }
                        else
                        {
                            if (repairedArchiveHash is null
                                || currentArchiveHash is null
                                || !currentArchiveHash.Equals(
                                    repairedArchiveHash,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                throw new IOException(
                                    "Archiwum zmieniło się poza zweryfikowaną naprawą; nie nadpisano go podczas rollbacku.");
                            }

                            File.Copy(beforeArchive, mod.ArchivePath, overwrite: true);
                            var restoredHash = await HashFileAsync(mod.ArchivePath, CancellationToken.None);
                            if (!restoredHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Cofnięte archiwum nie zgadza się z SHA-256.");
                            reverted.Add(mod.ArchivePath);
                        }
                    }
                    catch (Exception restoreException)
                    {
                        rollbackCompleted = false;
                        exception = new AggregateException(exception, restoreException);
                    }
                }
                if (snapshotId is not null && configuration is not null)
                {
                    try
                    {
                        var restore = await configuration.RestoreWithinOperationAsync(
                            game.Id,
                            snapshotId.Value,
                            CancellationToken.None);
                        if (!restore.Success)
                        {
                            rollbackCompleted = false;
                            exception = new AggregateException(
                                exception,
                                new InvalidOperationException(
                                    restore.ErrorMessage ?? "Nie udało się przywrócić zapisanej konfiguracji."));
                        }
                        else if (restore.UpdatedMods.Count > 0)
                        {
                            reverted.AddRange(restore.UpdatedMods
                                .Select(updatedMod => updatedMod.ArchivePath)
                                .OfType<string>());
                        }
                    }
                    catch (Exception restoreException)
                    {
                        rollbackCompleted = false;
                        exception = new AggregateException(exception, restoreException);
                    }
                }

                keepRecoveryCopy = !rollbackCompleted
                    && beforeArchive is not null
                    && File.Exists(beforeArchive);
                var failureReason = $"{exception.GetType().Name}: {exception.Message}";
                if (keepRecoveryCopy)
                    failureReason += $" Kopia archiwum do odzyskania została zachowana: {beforeArchive}";
                var failed = new SmartRepairResult
                {
                    PlanId = plan.Id,
                    Status = SmartRepairStatus.Failed,
                    Completed = false,
                    Description = rollbackCompleted
                        ? "Naprawa nie powiodła się; bezpieczne zmiany zostały cofnięte."
                        : "Naprawa nie powiodła się, a ROLLBACK jest niepełny; zachowano dostępne kopie odzyskiwania.",
                    VerifiedPaths = [],
                    RevertedPaths = reverted,
                    FailureReason = failureReason
                };
                await SaveHistoryAsync(plan, failed, CancellationToken.None);
                if (logger is not null)
                    await logger.WriteAsync("ERROR", $"SMART REPAIR failed: {exception}", CancellationToken.None);
                return failed;
            }
            finally
            {
                if (beforeArchive is not null && !keepRecoveryCopy)
                    await TemporaryPathCleanup.DeleteFileAsync(
                        beforeArchive,
                        "SMART REPAIR archive",
                        logger);
            }
        }
    }

    public async Task<IReadOnlyList<SmartRepairResult>> GetHistoryAsync(
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 5000);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT PlanId, Status, Completed, Description, FailureReason,
                   VerifiedPathsJson, RevertedPathsJson, CompletedAt
            FROM SmartRepairHistory
            ORDER BY CompletedAt DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var history = new List<SmartRepairResult>();
        while (await reader.ReadAsync(cancellationToken))
        {
            history.Add(new SmartRepairResult
            {
                PlanId = Guid.Parse(reader.GetString(0)),
                Status = Enum.Parse<SmartRepairStatus>(reader.GetString(1)),
                Completed = reader.GetInt32(2) != 0,
                Description = reader.GetString(3),
                FailureReason = reader.IsDBNull(4) ? null : reader.GetString(4),
                VerifiedPaths = DeserializeStrings(reader.GetString(5)),
                RevertedPaths = DeserializeStrings(reader.GetString(6)),
                CompletedAt = DateTimeOffset.Parse(reader.GetString(7))
            });
        }
        return history;
    }

    private async Task<Mod?> FindModAsync(
        DiagnosticEvent diagnostic,
        CancellationToken cancellationToken)
    {
        if (diagnostic.GameId is not { } gameId)
            return null;
        var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
        if (diagnostic.ModIds.Count == 1)
        {
            var idMatches = gameMods.Where(mod => mod.Id == diagnostic.ModIds[0]).ToArray();
            return idMatches.Length == 1 ? idMatches[0] : null;
        }
        if (diagnostic.ModIds.Count > 1 || diagnostic.ModNames.Count != 1)
            return null;

        var nameMatches = gameMods.Where(mod =>
            mod.Name.Equals(diagnostic.ModNames[0], StringComparison.OrdinalIgnoreCase)).ToArray();
        return nameMatches.Length == 1 ? nameMatches[0] : null;
    }

    private async Task<bool> HasVerifiedWarehouseCopyAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mod.ArchivePath))
            return false;
        return await warehouse.VerifyRecoveryCopyAsync(game, mod, cancellationToken);
    }

    private static SmartRepairPlan ManualPlan(
        DiagnosticEvent diagnostic,
        Game? game,
        Mod? mod,
        string reason) => new()
    {
        Id = Guid.NewGuid(),
        GameId = game?.Id ?? diagnostic.GameId ?? Guid.Empty,
        GameName = game?.Name ?? diagnostic.GameName,
        ModId = mod?.Id,
        ModName = mod?.Name ?? diagnostic.ModNames.FirstOrDefault(),
        DiagnosticId = diagnostic.Id,
        Kind = SmartRepairKind.ManualAction,
        Status = SmartRepairStatus.ManualRequired,
        Reason = reason,
        Consequences = "Nie zmieniono plików ani konfiguracji.",
        PossibleSolutions =
        [
            "Sprawdź szczegóły diagnostyczne i zweryfikuj problem ręcznie.",
            "Nie wykonuj naprawy, dopóki Relay nie ma pewnego stanu i zweryfikowanej kopii."
        ],
        ProtectionSteps =
        [
            "Brak automatycznej zmiany.",
            "Nie pobieraj brakujących modów automatycznie.",
            "Zachowaj bieżące pliki i konfigurację."
        ],
        CanRollback = false
    };

    private static IReadOnlyList<string> GetChangedPaths(Mod mod, Game game)
    {
        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(mod.ArchivePath))
            paths.Add(mod.ArchivePath);
        if (!string.IsNullOrWhiteSpace(mod.DeploymentFilesJson))
        {
            try
            {
                foreach (var deployment in JsonSerializer.Deserialize<List<ModDeploymentFile>>(
                             mod.DeploymentFilesJson, JsonOptions) ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(deployment.DestinationPath))
                        paths.Add(deployment.DestinationPath);
                }
            }
            catch (JsonException)
            {
                // Keep the archive/game fallback; malformed registry JSON is not a repair target.
            }
        }
        if (paths.Count == 0)
            paths.Add(game.InstallPath);
        return paths;
    }

    private async Task<string?> TryCopyArchiveBackupAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
            return null;
        var backupFolder = Path.Combine(paths.BackupsDirectory, "SmartRepair", game.Id.ToString("N"));
        Directory.CreateDirectory(backupFolder);
        var backupPath = Path.Combine(backupFolder,
            $"{mod.Id:N}-{Guid.NewGuid():N}-{Path.GetFileName(mod.ArchivePath)}");
        var expectedHash = await HashFileAsync(mod.ArchivePath, cancellationToken);
        await using (var source = File.OpenRead(mod.ArchivePath))
        await using (var destination = File.Create(backupPath))
        {
            await source.CopyToAsync(destination, cancellationToken);
        }
        var backupHash = await HashFileAsync(backupPath, cancellationToken);
        if (!backupHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            await TemporaryPathCleanup.DeleteFileAsync(
                backupPath,
                "SMART REPAIR archive",
                logger);
            return null;
        }
        return backupPath;
    }

    private static async Task<string> HashFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task<SmartRepairResult> FailAsync(
        SmartRepairPlan plan,
        string reason,
        CancellationToken cancellationToken)
    {
        var result = new SmartRepairResult
        {
            PlanId = plan.Id,
            Status = SmartRepairStatus.Blocked,
            Completed = false,
            Description = reason,
            VerifiedPaths = [],
            FailureReason = reason
        };
        await SaveHistoryAsync(plan, result, cancellationToken);
        return result;
    }

    private async Task SaveHistoryAsync(
        SmartRepairPlan plan,
        SmartRepairResult result,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO SmartRepairHistory (
                PlanId, GameId, GameName, ModId, ModName, DiagnosticId, Kind, Status,
                Completed, Description, FailureReason, VerifiedPathsJson, RevertedPathsJson, CompletedAt)
            VALUES (
                $planId, $gameId, $gameName, $modId, $modName, $diagnosticId, $kind, $status,
                $completed, $description, $failureReason, $verified, $reverted, $completedAt)
            ON CONFLICT(PlanId) DO UPDATE SET
                Status=excluded.Status, Completed=excluded.Completed,
                Description=excluded.Description, FailureReason=excluded.FailureReason,
                VerifiedPathsJson=excluded.VerifiedPathsJson,
                RevertedPathsJson=excluded.RevertedPathsJson, CompletedAt=excluded.CompletedAt;
            """;
        command.Parameters.AddWithValue("$planId", plan.Id.ToString("D"));
        command.Parameters.AddWithValue("$gameId", plan.GameId.ToString("D"));
        command.Parameters.AddWithValue("$gameName", plan.GameName);
        command.Parameters.AddWithValue("$modId", plan.ModId?.ToString("D") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$modName", plan.ModName ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$diagnosticId", plan.DiagnosticId);
        command.Parameters.AddWithValue("$kind", plan.Kind.ToString());
        command.Parameters.AddWithValue("$status", result.Status.ToString());
        command.Parameters.AddWithValue("$completed", result.Completed ? 1 : 0);
        command.Parameters.AddWithValue("$description", result.Description);
        command.Parameters.AddWithValue("$failureReason", result.FailureReason ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$verified", JsonSerializer.Serialize(result.VerifiedPaths, JsonOptions));
        command.Parameters.AddWithValue("$reverted", JsonSerializer.Serialize(result.RevertedPaths, JsonOptions));
        command.Parameters.AddWithValue("$completedAt", result.CompletedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 5
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static IReadOnlyList<string> DeserializeStrings(string json)
    {
        return JsonSerializer.Deserialize<List<string>>(json, JsonOptions)
            ?? throw new JsonException("SMART REPAIR history path data is null.");
    }
}
