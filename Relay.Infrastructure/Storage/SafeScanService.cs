using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class SafeScanService : ISafeScanService
{
    private readonly AppDataPaths _paths;
    private readonly IModRepository _mods;
    private readonly IModLibraryService _library;
    private readonly IRelayShieldService _shield;
    private readonly IModShieldResults _results;
    private readonly IRunningGameDetector _runningGameDetector;
    private readonly IGameOperationState? _gameOperations;

    public SafeScanService(
        AppDataPaths paths,
        IModRepository mods,
        IModLibraryService library,
        IRelayShieldService shield,
        IModShieldResults? results = null,
        IRunningGameDetector? runningGameDetector = null,
        IGameOperationState? gameOperations = null)
    {
        _paths = paths;
        _mods = mods;
        _library = library;
        _shield = shield;
        _results = results ?? new ModShieldResults(paths);
        _runningGameDetector = runningGameDetector ?? new RunningGameDetector();
        _gameOperations = gameOperations;
    }

    public event EventHandler<SafeScanProgress>? ProgressChanged;

    public async Task<SafeScanResult> ScanAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mods);
        if (mods.Any(mod => mod.GameId != game.Id))
            throw new ArgumentException("All mods must belong to the scanned game.", nameof(mods));
        if (await HasPendingRecoveryAsync(game.Id, cancellationToken))
            throw new InvalidOperationException(
                "Poprzedni Safe Scan wymaga wyjaśnienia stanu odzyskiwania przed rozpoczęciem kolejnego skanowania.");
        if (await _runningGameDetector.IsRunningAsync(game, cancellationToken))
            throw new InvalidOperationException(
                "Zamknij uruchomioną grę przed rozpoczęciem Safe Scan.");
        using var operation = _gameOperations?.BeginOperation(game.Id);
        _paths.EnsureDirectories();
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureTableAsync(connection, cancellationToken);

        var active = mods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .OrderBy(mod => mod.ModType.StartsWith("Relay Managed Loader:", StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0)
            .ToList();
        var sessionId = Guid.NewGuid();
        await SaveSessionAsync(connection, sessionId, game, active, [], [], "STARTED", cancellationToken);
        Report(2, 0, mods.Count, "Zapisano punkt odzyskiwania Safe Scan.");

        foreach (var mod in active.OrderBy(mod => mod.ModType.StartsWith(
                     "Relay Managed Loader:",
                     StringComparison.OrdinalIgnoreCase)
                 ? 1
                 : 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await _library.WithdrawForSafeScanAsync(mod, cancellationToken);
            var updated = mod with
            {
                Status = result.Status,
                CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
                DeploymentMethod = result.DeploymentMethod,
                ErrorMessage = result.ErrorMessage
            };
            await _mods.UpsertAsync(updated, cancellationToken);
            if (!updated.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase))
            {
                await SaveSessionAsync(
                    connection,
                    sessionId,
                    game,
                    active,
                    [],
                    [mod.Id],
                    "RECOVERY_REQUIRED",
                    cancellationToken);
                throw new InvalidOperationException(
                    $"Nie udało się bezpiecznie wycofać moda {mod.Name}. Safe Scan został zatrzymany. "
                    + (result.ErrorMessage ?? "Stan wdrożenia wymaga sprawdzenia."));
            }
        }

        await SaveSessionAsync(connection, sessionId, game, active, [], [], "DEPLOYMENTS_WITHDRAWN", cancellationToken);
        Report(10, 0, mods.Count, "Aktywne wdrożenia zostały wycofane.");

        var cleanIds = new List<Guid>();
        var blockedIds = new List<Guid>();
        var updatedMods = new Dictionary<Guid, Mod>();
        var threatCount = 0;
        var errorCount = 0;

        for (var index = 0; index < mods.Count; index++)
        {
            var mod = mods[index];
            cancellationToken.ThrowIfCancellationRequested();
            await _results.InvalidateAsync(mod, cancellationToken);
            var percent = 10 + (int)Math.Round((index + 1) * 80d / Math.Max(1, mods.Count));
            Report(percent, index + 1, mods.Count, $"Skanowanie: {mod.Name}");

            if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
            {
                errorCount++;
                blockedIds.Add(mod.Id);
                var updated = mod with
                {
                    Status = "BŁĄD",
                    ErrorMessage = "Brak archiwum moda w trwałym magazynie Relay."
                };
                await _mods.UpsertAsync(updated, cancellationToken);
                updatedMods[mod.Id] = updated;
                continue;
            }

            try
            {
                var scan = await _shield.ScanAsync(mod.ArchivePath, cancellationToken, game.Id, mod.Id);
                RelayShieldScanResult? workScan = null;
                var workPath = ModLibraryService.GetWorkDirectory(mod.ArchivePath, ModLibraryService.IsManagedLoaderMod(mod));
                if (scan.Status.Equals("CLEAN", StringComparison.OrdinalIgnoreCase)
                    && scan.ExitCode == 0 && scan.ThreatCount == 0 && scan.DetectedThreats.Count == 0
                    && Directory.Exists(workPath)
                    && Directory.EnumerateFiles(workPath, "*", SearchOption.AllDirectories).Any())
                {
                    workScan = await _shield.ScanAsync(workPath, cancellationToken, game.Id, mod.Id);
                }
                await _results.RecordAsync(mod, scan, workScan, cancellationToken);
                var effectiveScan = workScan ?? scan;
                if (effectiveScan.Status.Equals("CLEAN", StringComparison.OrdinalIgnoreCase)
                    && effectiveScan.ExitCode == 0 && effectiveScan.ThreatCount == 0
                    && effectiveScan.DetectedThreats.Count == 0 && !effectiveScan.WasQuarantined)
                {
                    var verified = await _results.GetSummaryAsync(game.Id, [mod], cancellationToken);
                    if (verified.Clean != 1)
                        throw new IOException("Zawartość moda zmieniła się podczas skanowania.");
                    cleanIds.Add(mod.Id);
                    updatedMods[mod.Id] = mod;
                    continue;
                }

                blockedIds.Add(mod.Id);
                if (effectiveScan.Status.Equals("THREAT_FOUND", StringComparison.OrdinalIgnoreCase)
                    || effectiveScan.Status.Equals("QUARANTINE", StringComparison.OrdinalIgnoreCase)
                    || effectiveScan.ThreatCount > 0 || effectiveScan.DetectedThreats.Count > 0
                    || effectiveScan.WasQuarantined)
                    threatCount++;
                else
                    errorCount++;

                var updated = mod with
                {
                    Status = "BŁĄD",
                    ErrorMessage = effectiveScan.Status.Equals("THREAT_FOUND", StringComparison.OrdinalIgnoreCase)
                        ? "Zagrożenie wykryte przez Relay Shield."
                        : $"Safe Scan zakończył się stanem {effectiveScan.Status}."
                };
                await _mods.UpsertAsync(updated, cancellationToken);
                updatedMods[mod.Id] = updated;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errorCount++;
                blockedIds.Add(mod.Id);
                var updated = mod with
                {
                    Status = "BŁĄD",
                    ErrorMessage = "Błąd skanowania Relay Shield: " + exception.Message
                };
                await _mods.UpsertAsync(updated, cancellationToken);
                updatedMods[mod.Id] = updated;
            }
        }

        await SaveSessionAsync(
            connection,
            sessionId,
            game,
            active,
            cleanIds,
            blockedIds,
            "SCAN_COMPLETE",
            cancellationToken);

        var restoredIds = new List<string>();
        foreach (var mod in active.OrderBy(mod => mod.ModType.StartsWith(
                     "Relay Managed Loader:",
                     StringComparison.OrdinalIgnoreCase)
                 ? 0
                 : 1))
        {
            if (!cleanIds.Contains(mod.Id))
                continue;

            cancellationToken.ThrowIfCancellationRequested();
            var verified = await _results.GetSummaryAsync(game.Id, [mod], cancellationToken);
            if (verified.Clean != 1)
            {
                cleanIds.Remove(mod.Id);
                blockedIds.Add(mod.Id);
                errorCount++;
                var invalidated = mod with
                {
                    Status = "BŁĄD",
                    ErrorMessage = "Zawartość moda zmieniła się po skanowaniu; wdrożenie pozostaje wycofane."
                };
                await _mods.UpsertAsync(invalidated, cancellationToken);
                updatedMods[mod.Id] = invalidated;
                await SaveSessionAsync(connection, sessionId, game, active, cleanIds, blockedIds,
                    "SCAN_COMPLETE", cancellationToken);
                continue;
            }
            var result = await RestoreModAsync(mod, game.InstallPath, cancellationToken);
            var updated = mod with
            {
                Status = result.Status,
                CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
                DeploymentMethod = result.DeploymentMethod,
                ErrorMessage = result.ErrorMessage
            };
            await _mods.UpsertAsync(updated, cancellationToken);
            updatedMods[mod.Id] = updated;
            if (result.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                restoredIds.Add(mod.Id.ToString("D"));
            else
                blockedIds.Add(mod.Id);
        }

        await SaveSessionAsync(
            connection,
            sessionId,
            game,
            active,
            cleanIds,
            blockedIds,
            "COMPLETED",
            cancellationToken);

        Report(100, mods.Count, mods.Count, "Safe Scan zakończony.");
        return new SafeScanResult
        {
            GameId = game.Id,
            ActiveBeforeScan = active.Count,
            Scanned = mods.Count,
            Clean = cleanIds.Count,
            Threats = threatCount,
            Errors = errorCount,
            UpdatedMods = updatedMods.Values.ToList(),
            RestoredModIds = restoredIds
        };
    }

    public async Task RecoverInterruptedSessionsAsync(CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectories();
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureTableAsync(connection, cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, GameId, GameInstallPath, ActiveModIdsJson, CleanModIdsJson, BlockedModIdsJson, State
            FROM SafeScanSessions
            WHERE State != 'COMPLETED';
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var sessions = new List<(Guid Id, Guid GameId, string InstallPath, List<Guid> Active, List<Guid> Clean, List<Guid> Blocked, string State)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            sessions.Add((
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.GetString(2),
                ParseIds(reader.GetString(3)),
                ParseIds(reader.GetString(4)),
                ParseIds(reader.GetString(5)),
                reader.GetString(6)));
        }
        await reader.DisposeAsync();

        var unresolvedSessions = new List<Guid>();
        foreach (var session in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (session.State.Equals("RECOVERY_REQUIRED", StringComparison.OrdinalIgnoreCase)
                || (session.State.Equals("STARTED", StringComparison.OrdinalIgnoreCase)
                    && session.Active.Count > 0))
            {
                unresolvedSessions.Add(session.GameId);
                continue;
            }
            using var operation = _gameOperations?.BeginOperation(session.GameId);
            var mods = await _mods.GetByGameAsync(session.GameId, cancellationToken);
            foreach (var mod in mods
                         .Where(mod => session.Active.Contains(mod.Id))
                         .OrderBy(mod => mod.ModType.StartsWith(
                             "Relay Managed Loader:",
                             StringComparison.OrdinalIgnoreCase)
                             ? 0
                             : 1))
            {
                if (session.Clean.Contains(mod.Id) &&
                    session.State.Equals("SCAN_COMPLETE", StringComparison.OrdinalIgnoreCase) &&
                    (await _results.GetSummaryAsync(session.GameId, [mod], cancellationToken)).Clean == 1)
                {
                    var result = await RestoreModAsync(mod, session.InstallPath, cancellationToken);
                    await _mods.UpsertAsync(mod with
                    {
                        Status = result.Status,
                        CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
                        BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
                        DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
                        DeploymentMethod = result.DeploymentMethod,
                        ErrorMessage = result.ErrorMessage
                    }, cancellationToken);
                }
                else
                {
                    await _mods.UpsertAsync(mod with
                    {
                        Status = "BŁĄD",
                        ErrorMessage = "Safe Scan został przerwany; wdrożenie pozostaje wycofane."
                    }, cancellationToken);
                }
            }

            await using var complete = connection.CreateCommand();
            complete.CommandText =
                "UPDATE SafeScanSessions SET State = 'COMPLETED', UpdatedAt = $updatedAt WHERE Id = $id;";
            complete.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            complete.Parameters.AddWithValue("$id", session.Id.ToString("D"));
            await complete.ExecuteNonQueryAsync(cancellationToken);
        }

        if (unresolvedSessions.Count > 0)
        {
            throw new InvalidOperationException(
                "Safe Scan nie może potwierdzić bezpiecznego wycofania wszystkich wdrożeń. "
                + "Stan odzyskiwania pozostaje otwarty dla gier: "
                + string.Join(", ", unresolvedSessions.Select(id => id.ToString("D")))
                + ". Sprawdź szczegóły błędów modów i nie zmieniaj ręcznie plików gry.");
        }
    }

    public async Task<bool> HasPendingRecoveryAsync(
        Guid gameId,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_paths.ShieldDatabasePath))
            return false;

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.ShieldDatabasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1
                FROM sqlite_master
                WHERE type = 'table' AND name = 'SafeScanSessions'
            );
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 0)
            return false;

        command.CommandText = """
            SELECT EXISTS(
                SELECT 1
                FROM SafeScanSessions
                WHERE GameId = $gameId AND State != 'COMPLETED'
            );
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private async Task SaveSessionAsync(
        SqliteConnection connection,
        Guid id,
        Game game,
        IReadOnlyList<Mod> active,
        IReadOnlyList<Guid> clean,
        IReadOnlyList<Guid> blocked,
        string state,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO SafeScanSessions
                (Id, GameId, GameInstallPath, ActiveModIdsJson, CleanModIdsJson, BlockedModIdsJson, State, UpdatedAt)
            VALUES
                ($id, $gameId, $installPath, $active, $clean, $blocked, $state, $updatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                ActiveModIdsJson = excluded.ActiveModIdsJson,
                CleanModIdsJson = excluded.CleanModIdsJson,
                BlockedModIdsJson = excluded.BlockedModIdsJson,
                State = excluded.State,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
        command.Parameters.AddWithValue("$installPath", game.InstallPath);
        command.Parameters.AddWithValue("$active", JsonSerializer.Serialize(active.Select(mod => mod.Id.ToString("D"))));
        command.Parameters.AddWithValue("$clean", JsonSerializer.Serialize(clean));
        command.Parameters.AddWithValue("$blocked", JsonSerializer.Serialize(blocked));
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$state", state);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.ShieldDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        };
        var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task EnsureTableAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS SafeScanSessions (
                Id TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                GameInstallPath TEXT NOT NULL,
                ActiveModIdsJson TEXT NOT NULL,
                CleanModIdsJson TEXT NOT NULL,
                BlockedModIdsJson TEXT NOT NULL,
                State TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static List<Guid> ParseIds(string json)
    {
        try
        {
            var ids = JsonSerializer.Deserialize<List<string>>(json)
                ?? throw new InvalidDataException("Safe Scan recovery state contains no mod ID list.");
            var parsed = new List<Guid>(ids.Count);
            foreach (var id in ids)
            {
                if (!Guid.TryParse(id, out var parsedId))
                    throw new InvalidDataException("Safe Scan recovery state contains an invalid mod ID.");
                parsed.Add(parsedId);
            }
            return parsed;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Safe Scan recovery state is corrupted.", exception);
        }
    }

    private Task<ModImportResult> RestoreModAsync(
        Mod mod,
        string installPath,
        CancellationToken cancellationToken)
    {
        if (mod.ModType.StartsWith("Relay Managed Loader:", StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyCollection<string> deploymentPaths;
            if (string.IsNullOrWhiteSpace(mod.DeploymentFilesJson))
            {
                deploymentPaths = [];
            }
            else
            {
                var deployments = JsonSerializer.Deserialize<List<ModDeploymentFile>>(
                    mod.DeploymentFilesJson)
                    ?? throw new InvalidDataException("Rejestr plików loadera jest pusty lub nieprawidłowy.");
                deploymentPaths = deployments.Select(item => item.DestinationPath).ToArray();
            }

            return _library.InstallManagedLoaderAsync(
                mod,
                installPath,
                deploymentPaths,
                cancellationToken);
        }

        return _library.InstallAsync(mod, installPath, null, cancellationToken);
    }

    private void Report(int percent, int processed, int total, string description)
    {
        ProgressChanged?.Invoke(this, new SafeScanProgress(percent, processed, total, description));
    }
}
