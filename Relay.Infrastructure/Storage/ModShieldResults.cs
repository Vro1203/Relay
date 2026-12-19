using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class ModShieldResults(AppDataPaths paths) : IModShieldResults
{
    private static readonly string EmptyHash = Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant();

    public Task InvalidateAsync(Mod mod, CancellationToken cancellationToken = default) =>
        SaveAsync(mod, string.Empty, string.Empty, "UNVERIFIED", cancellationToken);

    public async Task RecordAsync(
        Mod mod, RelayShieldScanResult archive, RelayShieldScanResult? work,
        CancellationToken cancellationToken = default)
    {
        ValidateScope(mod, archive);
        if (work is not null)
            ValidateScope(mod, work);
        var workPath = ModLibraryService.GetWorkDirectory(mod.ArchivePath!, ModLibraryService.IsManagedLoaderMod(mod));
        var workHash = await HashWorkAsync(workPath, cancellationToken);
        var status = Outcome(archive);
        if (status == "CLEAN" && work is not null
            && (workHash != EmptyHash || string.Equals(
                Path.GetFullPath(work.TargetPath), Path.GetFullPath(workPath), StringComparison.OrdinalIgnoreCase)))
        {
            status = Outcome(work);
            workHash = work.Sha256;
        }
        else if (status == "CLEAN" && workHash != EmptyHash)
        {
            status = "UNVERIFIED";
            workHash = string.Empty;
        }

        await SaveAsync(mod, archive.Sha256, workHash, status, cancellationToken);
    }

    private async Task SaveAsync(
        Mod mod, string archiveHash, string workHash, string status, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO GameModShieldResults
                (Id, GameId, ModId, ArchiveHash, WorkHash, Status, ScannedAt)
            VALUES ($id, $game, $mod, $archive, $work, $status, $time);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$game", mod.GameId.ToString("D"));
        command.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
        command.Parameters.AddWithValue("$archive", archiveHash);
        command.Parameters.AddWithValue("$work", workHash);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ModShieldSummary> GetSummaryAsync(
        Guid gameId, IReadOnlyList<Mod> mods, CancellationToken cancellationToken = default)
    {
        if (mods.Any(mod => mod.GameId != gameId))
            throw new ArgumentException("All mods must belong to the requested game.", nameof(mods));

        await using var connection = await OpenAsync(cancellationToken);
        var clean = 0;
        var threats = 0;
        var errors = 0;
        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT Id, ArchiveHash, WorkHash, Status FROM GameModShieldResults
                WHERE GameId = $game AND ModId = $mod ORDER BY rowid DESC LIMIT 1;
                """;
            command.Parameters.AddWithValue("$game", gameId.ToString("D"));
            command.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                var legacyStatus = await TryMigrateLegacyResultAsync(connection, mod, cancellationToken);
                switch (legacyStatus)
                {
                    case "CLEAN": clean++; break;
                    case "THREAT": threats++; break;
                    case "ERROR": errors++; break;
                }
                continue;
            }
            var resultId = reader.GetString(0);
            var archiveHash = reader.GetString(1);
            var workHash = reader.GetString(2);
            var status = reader.GetString(3);
            await reader.DisposeAsync();
            if (string.IsNullOrEmpty(archiveHash) || string.IsNullOrEmpty(workHash)
                || status == "UNVERIFIED")
                continue;

            var actualArchive = string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath)
                ? string.Empty
                : await RelayShieldService.CalculateTargetHashAsync(mod.ArchivePath, cancellationToken);
            var actualWork = string.IsNullOrWhiteSpace(mod.ArchivePath)
                ? string.Empty
                : await HashWorkAsync(ModLibraryService.GetWorkDirectory(
                    mod.ArchivePath, ModLibraryService.IsManagedLoaderMod(mod)), cancellationToken);
            if (!string.Equals(archiveHash, actualArchive, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(workHash, actualWork, StringComparison.OrdinalIgnoreCase))
            {
                await using var invalidate = connection.CreateCommand();
                invalidate.CommandText = """
                    INSERT INTO GameModShieldResults (Id, GameId, ModId, ArchiveHash, WorkHash, Status, ScannedAt)
                    SELECT $newId, $game, $mod, '', '', 'UNVERIFIED', $time
                    WHERE (SELECT Id FROM GameModShieldResults
                           WHERE GameId = $game AND ModId = $mod
                           ORDER BY rowid DESC LIMIT 1) = $previous;
                    """;
                invalidate.Parameters.AddWithValue("$newId", Guid.NewGuid().ToString("D"));
                invalidate.Parameters.AddWithValue("$game", gameId.ToString("D"));
                invalidate.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
                invalidate.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                invalidate.Parameters.AddWithValue("$previous", resultId);
                await invalidate.ExecuteNonQueryAsync(cancellationToken);
                continue;
            }
            switch (status)
            {
                case "CLEAN": clean++; break;
                case "THREAT": threats++; break;
                default: errors++; break;
            }
        }
        return new ModShieldSummary(mods.Count, clean, threats, errors, mods.Count - clean - threats - errors);
    }

    private async Task<string?> TryMigrateLegacyResultAsync(
        SqliteConnection connection, Mod mod, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath)
            || await HashWorkAsync(ModLibraryService.GetWorkDirectory(
                mod.ArchivePath, ModLibraryService.IsManagedLoaderMod(mod)), cancellationToken) != EmptyHash)
            return null;

        await using var lookup = connection.CreateCommand();
        lookup.CommandText = """
            SELECT Sha256, Status, ExitCode, ThreatCount, WasQuarantined, DetectedThreatsJson
            FROM RelayShieldScans WHERE TargetPath = $path COLLATE NOCASE
                AND ((GameId = $game AND ModId = $mod)
                     OR (GameId IS NULL AND ModId IS NULL AND $legacy = 1))
            ORDER BY ScannedAt DESC, rowid DESC LIMIT 1;
            """;
        lookup.Parameters.AddWithValue("$path", Path.GetFullPath(mod.ArchivePath));
        lookup.Parameters.AddWithValue("$game", mod.GameId.ToString("D"));
        lookup.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
        lookup.Parameters.AddWithValue("$legacy", await HasMatchingWarehouseManifestsAsync(mod, cancellationToken) ? 1 : 0);
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        var hash = reader.GetString(0);
        var scanStatus = reader.GetString(1);
        var exitCode = reader.GetInt32(2);
        var threatCount = reader.GetInt32(3);
        var quarantined = reader.GetInt64(4) != 0;
        var threats = JsonSerializer.Deserialize<List<string>>(reader.GetString(5))
            ?? throw new InvalidDataException("Nieprawidłowa historia zagrożeń SHIELD.");
        await reader.DisposeAsync();
        if (string.IsNullOrEmpty(hash)
            || !string.Equals(hash, await RelayShieldService.CalculateTargetHashAsync(mod.ArchivePath, cancellationToken),
                StringComparison.OrdinalIgnoreCase))
            return null;

        var status = Outcome(new RelayShieldScanResult
        {
            TargetPath = mod.ArchivePath,
            TargetName = Path.GetFileName(mod.ArchivePath),
            Status = scanStatus,
            ExitCode = exitCode,
            Output = string.Empty,
            Sha256 = hash,
            ThreatCount = threatCount,
            WasQuarantined = quarantined,
            DetectedThreats = threats
        });
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO GameModShieldResults (Id, GameId, ModId, ArchiveHash, WorkHash, Status, ScannedAt)
            SELECT $id, $game, $mod, $hash, $work, $status, $time
            WHERE NOT EXISTS (SELECT 1 FROM GameModShieldResults WHERE GameId = $game AND ModId = $mod);
            """;
        insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        insert.Parameters.AddWithValue("$game", mod.GameId.ToString("D"));
        insert.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
        insert.Parameters.AddWithValue("$hash", hash);
        insert.Parameters.AddWithValue("$work", EmptyHash);
        insert.Parameters.AddWithValue("$status", status);
        insert.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
        return await insert.ExecuteNonQueryAsync(cancellationToken) == 1 ? status : null;
    }

    private async Task<bool> HasMatchingWarehouseManifestsAsync(Mod mod, CancellationToken cancellationToken)
    {
        var archive = Path.GetFullPath(mod.ArchivePath!);
        var relative = Path.GetRelativePath(paths.ModsDirectory, archive);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
            return false;
        var modFolder = Path.GetDirectoryName(archive)!;
        var gameFolder = Path.GetDirectoryName(modFolder);
        if (gameFolder is null)
            return false;
        var modManifest = Path.Combine(modFolder, ".relay-manifest.json");
        var gameManifest = Path.Combine(gameFolder, ".relay-manifest.json");
        if (!File.Exists(modManifest) || !File.Exists(gameManifest))
            return false;
        await using var modStream = File.OpenRead(modManifest);
        using var modDocument = await JsonDocument.ParseAsync(modStream, cancellationToken: cancellationToken);
        await using var gameStream = File.OpenRead(gameManifest);
        using var gameDocument = await JsonDocument.ParseAsync(gameStream, cancellationToken: cancellationToken);
        return modDocument.RootElement.TryGetProperty("ModId", out var modId)
            && Guid.TryParse(modId.GetString(), out var parsedMod) && parsedMod == mod.Id
            && modDocument.RootElement.TryGetProperty("GameId", out var modGameId)
            && Guid.TryParse(modGameId.GetString(), out var parsedModGame) && parsedModGame == mod.GameId
            && gameDocument.RootElement.TryGetProperty("GameId", out var gameId)
            && Guid.TryParse(gameId.GetString(), out var parsedGame) && parsedGame == mod.GameId;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(new SqliteConnectionStringBuilder
        {
            DataSource = paths.ShieldDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS GameModShieldResults (
                Id TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                ArchiveHash TEXT NOT NULL,
                WorkHash TEXT NOT NULL,
                Status TEXT NOT NULL,
                ScannedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_GameModShieldResults_GameMod
                ON GameModShieldResults (GameId, ModId, ScannedAt DESC);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static void ValidateScope(Mod mod, RelayShieldScanResult scan)
    {
        if ((scan.GameId is { } gameId && gameId != mod.GameId)
            || (scan.ModId is { } modId && modId != mod.Id))
            throw new ArgumentException("Scan result does not belong to this game and mod.", nameof(scan));
    }

    private static async Task<string> HashWorkAsync(string path, CancellationToken cancellationToken) =>
        Directory.Exists(path)
            ? await RelayShieldService.CalculateTargetHashAsync(path, cancellationToken)
            : EmptyHash;

    private static string Outcome(RelayShieldScanResult scan)
    {
        if (scan.Status.Equals("THREAT_FOUND", StringComparison.OrdinalIgnoreCase)
            || scan.Status.Equals("QUARANTINE", StringComparison.OrdinalIgnoreCase)
            || scan.WasQuarantined || scan.ThreatCount > 0 || scan.DetectedThreats.Count > 0)
            return "THREAT";
        return scan.Status.Equals("CLEAN", StringComparison.OrdinalIgnoreCase) && scan.ExitCode == 0
            ? "CLEAN"
            : "ERROR";
    }
}
