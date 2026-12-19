using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;

namespace Relay.Infrastructure.Database;

internal static class SqliteModConflictStore
{
    private const long MaximumIndexedEntryBytes = 32L * 1024 * 1024;
    private const int MaximumGodotArchiveEntryBytes = 16 * 1024 * 1024;
    private const int MaximumPckFallbackBytes = 256 * 1024;
    private const int MaximumPckFallbackPaths = 1024;
    private static readonly HashSet<string> ExcludedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".dll", ".pck", ".pak", ".utoc", ".ucas"
        };

    public static async Task RefreshGameAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        CancellationToken cancellationToken)
    {
        if (!await TablesExistAsync(
                connection,
                transaction,
                ["Games", "Mods", "ModFileIndex", "ModConflictEdges", "ModConflictMembers"],
                cancellationToken))
            return;

        var gameIdText = gameId.ToString("D");
        var installPath = await ReadInstallPathAsync(
            connection, transaction, gameIdText, cancellationToken);

        var mods = await ReadModsAsync(
            connection, transaction, gameIdText, cancellationToken);

        await using (var deleteFiles = connection.CreateCommand())
        {
            deleteFiles.Transaction = transaction;
            deleteFiles.CommandText = "DELETE FROM ModFileIndex WHERE GameId = $gameId;";
            deleteFiles.Parameters.AddWithValue("$gameId", gameIdText);
            await deleteFiles.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var deleteEdges = connection.CreateCommand())
        {
            deleteEdges.Transaction = transaction;
            deleteEdges.CommandText = "DELETE FROM ModConflictEdges WHERE GameId = $gameId;";
            deleteEdges.Parameters.AddWithValue("$gameId", gameIdText);
            await deleteEdges.ExecuteNonQueryAsync(cancellationToken);
        }

        var registry = await ReadDeploymentRegistryAsync(
            connection, transaction, gameIdText, cancellationToken);

        var entries = new List<ModFileIndexEntry>();
        var unverifiedDeployments = new HashSet<(Guid ModId, string Destination)>();
        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var modEntries = registry.Where(item => item.ModId == mod.Id).ToArray();
            var isActive = IsActive(mod);

            if (modEntries.Length > 0)
            {
                foreach (var deployment in modEntries)
                {
                    var destination = NormalizeDestination(deployment.DestinationPath);
                    if (string.IsNullOrWhiteSpace(destination))
                        continue;
                    var extension = Path.GetExtension(destination);
                    if (ExcludedExtensions.Contains(extension))
                        continue;

                    var currentSize = deployment.Size;
                    string? currentSha = IsSha256(deployment.Sha256)
                        ? deployment.Sha256.ToLowerInvariant()
                        : null;
                    if (!isActive)
                    {
                        currentSize = deployment.Size;
                        currentSha = IsSha256(deployment.Sha256)
                            ? deployment.Sha256.ToLowerInvariant()
                            : null;
                    }
                    else if (File.Exists(destination))
                    {
                        try
                        {
                            var info = new FileInfo(destination);
                            currentSize = info.Length;
                            await using var stream = File.Open(
                                destination,
                                FileMode.Open,
                                FileAccess.Read,
                                FileShare.Read);
                            currentSha = await CalculateSha256Async(
                                stream,
                                cancellationToken,
                                MaximumIndexedEntryBytes);
                        }
                        catch (Exception exception) when (
                            exception is IOException
                            or UnauthorizedAccessException
                            or InvalidDataException)
                        {
                            currentSize = 0;
                            currentSha = null;
                        }
                    }
                    else
                    {
                        if (!isActive)
                        {
                            currentSize = deployment.Size;
                            currentSha = IsSha256(deployment.Sha256)
                                ? deployment.Sha256.ToLowerInvariant()
                                : null;
                        }
                        else
                        {
                            currentSize = 0;
                            currentSha = null;
                        }
                    }

                    if (isActive
                        && (!IsSha256(deployment.Sha256)
                            || !string.Equals(currentSha, deployment.Sha256, StringComparison.OrdinalIgnoreCase)
                            || currentSize != deployment.Size))
                    {
                        unverifiedDeployments.Add((mod.Id, destination));
                    }

                    entries.Add(new ModFileIndexEntry
                    {
                        GameId = gameId,
                        ModId = mod.Id,
                        ModVersion = mod.Version,
                        SourcePath = NormalizeSource(deployment.SourcePath),
                        DestinationPath = destination,
                        FileName = Path.GetFileName(destination),
                        Extension = extension,
                        Size = currentSize,
                        Sha256 = currentSha,
                        Engine = mod.Identity?.Engine ?? "Unknown",
                        Loader = mod.Identity?.RequiredModLoader
                            ?? mod.ModType,
                        IsActive = isActive
                    });
                }
            }
            else
            {
                await IndexArchiveAsync(entries, gameId, mod, isActive, installPath, cancellationToken);
            }
        }

        await PersistFilesAsync(connection, transaction, entries, cancellationToken);
        await DetectFileConflictsAsync(
            connection, transaction, gameId, entries, unverifiedDeployments, cancellationToken);
        await DetectDeclaredConflictsAsync(
            connection, transaction, gameId, mods, cancellationToken);
        await RefreshGodotConflictsAsync(
            connection, transaction, gameId, mods, cancellationToken);
        await RefreshUnrealConflictsAsync(
            connection, transaction, gameId, mods, cancellationToken);
        await RefreshUnityConflictsAsync(
            connection, transaction, gameId, mods, cancellationToken);
    }

    internal static async Task<IReadOnlyList<ModConflictEdge>> PreviewStagedResourcesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyList<Mod> currentMods,
        Mod stagedMod,
        CancellationToken cancellationToken)
    {
        if (!await TablesExistAsync(connection, transaction,
            [
                "Mods", "ModFileIndex", "ModConflictEdges", "ModConflictMembers",
                "ModGodotResourceIndex", "ModGodotScriptIndex", "ModUnrealResourceIndex",
                "ModUnityAssemblyIndex", "ModUnityHarmonyIndex", "ModUnityAssetIndex"
            ],
            cancellationToken))
        {
            throw new InvalidOperationException("Brakuje tabel indeksu zasobów WALKI.");
        }
        var storedMods = await ReadModsAsync(connection, transaction, gameId.ToString("D"), cancellationToken);
        var currentById = currentMods.ToDictionary(mod => mod.Id);
        if (stagedMod.GameId != gameId || storedMods.Count != currentById.Count
            || !currentById.ContainsKey(stagedMod.Id)
            || storedMods.Any(stored =>
                !currentById.TryGetValue(stored.Id, out var current)
                || current.GameId != gameId
                || current.Name != stored.Name
                || current.Version != stored.Version
                || current.Status != stored.Status
                || current.ModType != stored.ModType
                || current.ArchivePath != stored.ArchivePath
                || JsonSerializer.Serialize(current.Identity) != JsonSerializer.Serialize(stored.Identity)))
        {
            throw new InvalidOperationException("Lista modów zmieniła się przed podglądem zasobów aktualizacji.");
        }

        var plannedMods = storedMods.Select(stored => stored.Id == stagedMod.Id
            ? new ModRow(
                stored.Id, stagedMod.Name, stagedMod.Version, stored.Status,
                stagedMod.ModType, stagedMod.ArchivePath, stagedMod.Identity)
            : stored).ToArray();
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM ModConflictEdges WHERE GameId = $gameId;";
            delete.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await RefreshGodotConflictsAsync(
            connection, transaction, gameId, plannedMods, cancellationToken, includeNestedPck: true);
        await RefreshUnrealConflictsAsync(
            connection, transaction, gameId, plannedMods, cancellationToken, includeNestedPak: true);
        await RefreshUnityConflictsAsync(connection, transaction, gameId, plannedMods, cancellationToken);
        var snapshot = await ReadSnapshotAsync(connection, gameId, cancellationToken, transaction);
        return snapshot.Edges
            .Where(edge => edge.ModIds.Contains(stagedMod.Id))
            .Select(edge => edge with
            {
                State = ModConflictState.Unknown,
                Status = ModConflictState.Unknown,
                Severity = ModConflictSeverity.Unknown,
                Confidence = ModConflictConfidence.Low,
                Evidence = edge.Evidence.Append(
                    "Porównanie archiwów nie potwierdza pełnego planu wdrożenia zasobów.").ToArray()
            })
            .ToArray();
    }

    private sealed record DeploymentRow(
        Guid ModId,
        string SourcePath,
        string DestinationPath,
        string Sha256,
        long Size);

    private sealed record ModRow(
        Guid Id,
        string Name,
        string? Version,
        string Status,
        string ModType,
        string? ArchivePath,
        ModIdentity? Identity);

    private static async Task<bool> TablesExistAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyCollection<string> tableNames,
        CancellationToken cancellationToken)
    {
        foreach (var tableName in tableNames)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type = 'table' AND name = $tableName;
                """;
            command.Parameters.AddWithValue("$tableName", tableName);
            if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 0)
                return false;
        }
        return true;
    }

    public static async Task<ModConflictSnapshot> ReadSnapshotAsync(
        SqliteConnection connection,
        Guid gameId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var files = new List<ModFileIndexEntry>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT ModId, ModVersion, SourcePath, DestinationPath, FileName,
                       Extension, Size, Sha256, Engine, Loader, IsActive, IndexedAt
                FROM ModFileIndex
                WHERE GameId = $gameId
                ORDER BY DestinationPath, ModId;
                """;
            command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                files.Add(new ModFileIndexEntry
                {
                    GameId = gameId,
                    ModId = Guid.Parse(reader.GetString(0)),
                    ModVersion = reader.IsDBNull(1) ? null : reader.GetString(1),
                    SourcePath = reader.GetString(2),
                    DestinationPath = reader.GetString(3),
                    FileName = reader.GetString(4),
                    Extension = reader.GetString(5),
                    Size = reader.GetInt64(6),
                    Sha256 = reader.IsDBNull(7) ? null : reader.GetString(7),
                    Engine = reader.GetString(8),
                    Loader = reader.GetString(9),
                    IsActive = reader.GetInt32(10) != 0,
                    IndexedAt = DateTimeOffset.Parse(reader.GetString(11)),
                    Owners = [Guid.Parse(reader.GetString(0))]
                });
            }
        }

        var edges = new List<ModConflictEdge>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT Id, State, Reason, ProblemPathsJson, Severity, Confidence,
                       Source, EvidenceJson, Scope, Status, VerifiedAt
                FROM ModConflictEdges
                WHERE GameId = $gameId
                ORDER BY VerifiedAt, Reason;
                """;
            command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var edgeId = reader.GetString(0);
                edges.Add(new ModConflictEdge
                {
                    Id = Guid.Parse(edgeId),
                    GameId = gameId,
                    ModIds = await ReadMembersAsync(connection, edgeId, cancellationToken, transaction),
                    State = Enum.Parse<ModConflictState>(reader.GetString(1)),
                    Reason = reader.GetString(2),
                    ProblemPaths = JsonSerializer.Deserialize<IReadOnlyList<string>>(reader.GetString(3)) ?? [],
                    Severity = Enum.Parse<ModConflictSeverity>(reader.GetString(4)),
                    Confidence = Enum.Parse<ModConflictConfidence>(reader.GetString(5)),
                    Source = reader.GetString(6),
                    Evidence = JsonSerializer.Deserialize<IReadOnlyList<string>>(reader.GetString(7)) ?? [],
                    Scope = Enum.Parse<ModConflictScope>(reader.GetString(8)),
                    Status = Enum.Parse<ModConflictState>(reader.GetString(9)),
                    VerifiedAt = DateTimeOffset.Parse(reader.GetString(10))
                });
            }
        }

        return new ModConflictSnapshot { GameId = gameId, Files = files, Edges = edges };
    }

    private static async Task<IReadOnlyList<Guid>> ReadMembersAsync(
        SqliteConnection connection,
        string edgeId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction)
    {
        var members = new List<Guid>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT ModId FROM ModConflictMembers WHERE EdgeId = $edgeId ORDER BY ModId;";
        command.Parameters.AddWithValue("$edgeId", edgeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            members.Add(Guid.Parse(reader.GetString(0)));
        return members;
    }

    private static async Task<string?> ReadInstallPathAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string gameId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT InstallPath FROM Games WHERE Id = $gameId;";
        command.Parameters.AddWithValue("$gameId", gameId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<IReadOnlyList<ModRow>> ReadModsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string gameId,
        CancellationToken cancellationToken)
    {
        var result = new List<ModRow>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, Name, Version, Status, ModType, ArchivePath, IdentityJson
            FROM Mods
            WHERE GameId = $gameId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var identity = reader.IsDBNull(6)
                ? null
                : JsonSerializer.Deserialize<ModIdentity>(reader.GetString(6));
            result.Add(new ModRow(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                identity));
        }
        return result;
    }

    private static async Task<IReadOnlyList<DeploymentRow>> ReadDeploymentRegistryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string gameId,
        CancellationToken cancellationToken)
    {
        var result = new List<DeploymentRow>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ModId, SourcePath, DestinationPath, Sha256, Size
            FROM DeploymentRegistry
            WHERE GameId = $gameId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new DeploymentRow(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4)));
        }
        return result;
    }

    private static async Task IndexArchiveAsync(
        ICollection<ModFileIndexEntry> entries,
        Guid gameId,
        ModRow mod,
        bool isActive,
        string? installPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
            return;

        var extension = Path.GetExtension(mod.ArchivePath);
        if (extension.Equals(".pck", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            using var archive = extension.ToLowerInvariant() switch
            {
                ".rar" => RarArchive.OpenArchive(mod.ArchivePath),
                ".7z" => SevenZipArchive.OpenArchive(mod.ArchivePath),
                _ => ZipArchive.OpenArchive(mod.ArchivePath)
            };

            var count = 0;
            var isUnityMod =
                mod.Identity?.Engine.Contains("Unity", StringComparison.OrdinalIgnoreCase) == true
                || mod.Identity?.Engine.Equals("UN", StringComparison.OrdinalIgnoreCase) == true
                || mod.ModType.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
                || mod.ModType.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key) || count >= 10000)
                    continue;

                var relative = entry.Key.Replace('/', '\\').TrimStart('\\');
                if (isUnityMod && IsUnityPackageMetadataPath(relative))
                    continue;
                var fileExtension = Path.GetExtension(relative);
                if (ExcludedExtensions.Contains(fileExtension))
                    continue;

                var destination = NormalizeDestination(
                    string.IsNullOrWhiteSpace(installPath)
                        ? relative
                        : Path.GetFullPath(Path.Combine(installPath, relative)));
                if (string.IsNullOrWhiteSpace(destination))
                    continue;
                if (!string.IsNullOrWhiteSpace(installPath)
                    && !IsPathWithinRoot(installPath, destination))
                    continue;

                string? sha256;
                try
                {
                    using var stream = entry.OpenEntryStream();
                    sha256 = entry.Size > MaximumIndexedEntryBytes
                        ? null
                        : await CalculateSha256Async(
                            stream,
                            cancellationToken,
                            MaximumIndexedEntryBytes);
                }
                catch (Exception exception) when (
                    exception is IOException or InvalidDataException or ArchiveException)
                {
                    sha256 = null;
                }

                entries.Add(new ModFileIndexEntry
                {
                    GameId = gameId,
                    ModId = mod.Id,
                    ModVersion = mod.Version,
                    SourcePath = $"{NormalizeSource(mod.ArchivePath)}!/{relative.Replace('\\', '/')}",
                    DestinationPath = destination,
                    FileName = Path.GetFileName(destination),
                    Extension = fileExtension,
                    Size = entry.Size,
                    Sha256 = sha256,
                    Engine = mod.Identity?.Engine ?? "Unknown",
                    Loader = mod.Identity?.RequiredModLoader ?? mod.ModType,
                    IsActive = isActive
                });
                count++;
            }
        }
        catch (Exception exception) when (
            exception is IOException or InvalidDataException or UnauthorizedAccessException
            or ArchiveException)
        {
        }
    }

    private static async Task PersistFilesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyCollection<ModFileIndexEntry> entries,
        CancellationToken cancellationToken)
    {
        foreach (var entry in entries)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO ModFileIndex
                    (GameId, ModId, ModVersion, SourcePath, DestinationPath, FileName,
                     Extension, Size, Sha256, Engine, Loader, IsActive, IndexedAt)
                VALUES
                    ($gameId, $modId, $modVersion, $sourcePath, $destinationPath, $fileName,
                     $extension, $size, $sha256, $engine, $loader, $isActive, $indexedAt);
                """;
            command.Parameters.AddWithValue("$gameId", entry.GameId.ToString("D"));
            command.Parameters.AddWithValue("$modId", entry.ModId.ToString("D"));
            command.Parameters.AddWithValue("$modVersion", (object?)entry.ModVersion ?? DBNull.Value);
            command.Parameters.AddWithValue("$sourcePath", entry.SourcePath);
            command.Parameters.AddWithValue("$destinationPath", entry.DestinationPath);
            command.Parameters.AddWithValue("$fileName", entry.FileName);
            command.Parameters.AddWithValue("$extension", entry.Extension);
            command.Parameters.AddWithValue("$size", entry.Size);
            command.Parameters.AddWithValue("$sha256", (object?)entry.Sha256 ?? DBNull.Value);
            command.Parameters.AddWithValue("$engine", entry.Engine);
            command.Parameters.AddWithValue("$loader", entry.Loader);
            command.Parameters.AddWithValue("$isActive", entry.IsActive ? 1 : 0);
            command.Parameters.AddWithValue("$indexedAt", entry.IndexedAt.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task DetectFileConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<ModFileIndexEntry> entries,
        IReadOnlySet<(Guid ModId, string Destination)> unverifiedDeployments,
        CancellationToken cancellationToken)
    {
        foreach (var group in entries
                     .GroupBy(entry => entry.DestinationPath, StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(entry => entry.ModId).Distinct().ToArray();
            if (owners.Length < 2)
                continue;

            var ownerEntries = owners
                .Select(owner => group.First(entry => entry.ModId == owner))
                .ToArray();
            var hasMissingHash = ownerEntries.Any(entry => string.IsNullOrWhiteSpace(entry.Sha256));
            var hasUnverifiedDeployment = ownerEntries.Any(entry =>
                unverifiedDeployments.Contains((entry.ModId, entry.DestinationPath)));
            var hashes = ownerEntries
                .Select(entry => entry.Sha256)
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var hasInactive = ownerEntries.Any(entry => !entry.IsActive);
            var hasActive = ownerEntries.Any(entry => entry.IsActive);

            ModConflictState state;
            string reason;
            ModConflictSeverity severity;
            ModConflictScope scope;
            ModConflictConfidence confidence;
            IReadOnlyList<string> evidence;

            if (hasMissingHash || hasUnverifiedDeployment)
            {
                state = ModConflictState.Unknown;
                reason = hasUnverifiedDeployment
                    ? "Nie można potwierdzić aktywnego wdrożenia względem rejestru plików."
                    : "Brak kompletnych sum SHA-256 do rozstrzygnięcia kolizji.";
                severity = ModConflictSeverity.Unknown;
                scope = hasActive && hasInactive ? ModConflictScope.Mixed : hasInactive ? ModConflictScope.Potential : ModConflictScope.Current;
                confidence = ModConflictConfidence.Low;
                evidence = hasUnverifiedDeployment
                    ? ["Nie potwierdzono sumy SHA-256 lub rozmiaru aktywnego wdrożenia względem rejestru."]
                    : ["Jedna lub więcej sum SHA-256 nie jest dostępna."];
            }
            else if (hashes.Length == 1)
            {
                state = ModConflictState.SharedFile;
                reason = "Wiele modów wskazuje identyczną zawartość pod tą samą ścieżką.";
                severity = ModConflictSeverity.Minor;
                scope = hasActive && hasInactive ? ModConflictScope.Mixed : hasInactive ? ModConflictScope.Potential : ModConflictScope.Current;
                confidence = ModConflictConfidence.High;
                evidence = [$"Identyczny SHA-256: {hashes[0]}"];
            }
            else
            {
                var activeHashes = ownerEntries
                    .Where(entry => entry.IsActive)
                    .Select(entry => entry.Sha256)
                    .Where(hash => !string.IsNullOrWhiteSpace(hash))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                var activeConflict = activeHashes > 1;
                state = activeConflict || !hasInactive
                    ? ModConflictState.FileConflict
                    : ModConflictState.PotentialConflict;
                reason = "Różne pliki są skojarzone z identyczną ścieżką docelową.";
                severity = activeConflict || !hasInactive
                    ? ModConflictSeverity.Major
                    : ModConflictSeverity.Medium;
                scope = hasActive && hasInactive
                    ? ModConflictScope.Mixed
                    : hasInactive
                        ? ModConflictScope.Potential
                        : ModConflictScope.Current;
                confidence = ModConflictConfidence.High;
                evidence = ownerEntries
                    .Select(entry => $"{entry.ModId:D}: {entry.Sha256}")
                    .ToArray();
            }

            await PersistEdgeAsync(
                connection,
                transaction,
                gameId,
                owners,
                state,
                reason,
                [group.Key],
                severity,
                confidence,
                "FileIndex",
                evidence,
                scope,
                state,
                cancellationToken);
        }
    }

    private static async Task DetectDeclaredConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT SourceModId, DeclarationJson
            FROM ModDependencyGraphDeclarations
            WHERE GameId = $gameId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var declarations = new List<(Guid SourceModId, ModDependencyDeclaration Declaration)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var declaration = JsonSerializer.Deserialize<ModDependencyDeclaration>(reader.GetString(1));
            if (declaration is not null)
                declarations.Add((Guid.Parse(reader.GetString(0)), declaration));
        }

        foreach (var item in declarations.Where(item =>
                     item.Declaration.Kind == ModDependencyKind.Incompatible))
        {
            var target = ResolveDeclarationTarget(mods, item.Declaration);
            if (!target.HasValue)
                continue;

            var sourceActive = IsActive(mods.First(mod => mod.Id == item.SourceModId));
            var targetRow = mods.First(mod => mod.Id == target.Value);
            var targetActive = IsActive(targetRow);
            var scope = sourceActive && targetActive
                ? ModConflictScope.Current
                : sourceActive != targetActive
                    ? ModConflictScope.Mixed
                    : ModConflictScope.Potential;

            await PersistEdgeAsync(
                connection,
                transaction,
                gameId,
                [item.SourceModId, target.Value],
                ModConflictState.DeclaredConflict,
                "Deklarowana niekompatybilność w metadanych moda.",
                [],
                ModConflictSeverity.Medium,
                item.Declaration.Confidence == ModIdentityConfidence.Confirmed
                    ? ModConflictConfidence.High
                    : item.Declaration.Confidence == ModIdentityConfidence.Inferred
                        ? ModConflictConfidence.Medium
                        : ModConflictConfidence.Low,
                item.Declaration.Source,
                [$"Deklaracja: {item.Declaration.RawDeclaration}",
                 $"Źródło: {item.Declaration.Source}"],
                scope,
                ModConflictState.DeclaredConflict,
                cancellationToken);
        }
    }

    private sealed record GodotResource(
        string SourcePath,
        string ResourcePath,
        string ResourceType,
        long Size,
        string? Sha256,
        string? FormatVersion,
        ModConflictState AnalysisStatus);

    private sealed record GodotScriptInteraction(
        string ScriptPath,
        string FunctionName,
        string InteractionKind,
        string? TargetClass,
        string SourcePath,
        ModConflictState AnalysisStatus);

    private sealed record UnrealResource(
        string SourcePath,
        string ResourcePath,
        string ResourceType,
        long Size,
        string? Sha256,
        string PackageKind,
        string? FormatVersion,
        string? MountPoint,
        ModConflictState AnalysisStatus);

    private sealed record UnityAssembly(
        string SourcePath,
        string AssemblyName,
        string? AssemblyVersion,
        string? PluginId,
        string? Sha256,
        string? Runtime,
        string? Loader,
        string? Architecture,
        ModConflictState AnalysisStatus);

    private sealed record UnityHarmonyPatch(
        string SourcePath,
        string? TargetType,
        string? TargetMethod,
        string? Signature,
        string PatchKind,
        int? Priority,
        IReadOnlyList<string> Before,
        IReadOnlyList<string> After,
        ModConflictState AnalysisStatus);

    private sealed record UnityAsset(
        string SourcePath,
        string AssetPath,
        string AssetType,
        long Size,
        string? Sha256,
        ModConflictState AnalysisStatus);

    private static async Task RefreshGodotConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken,
        bool includeNestedPck = false)
    {
        if (!await TablesExistAsync(
                connection,
                transaction,
                ["ModGodotResourceIndex", "ModGodotScriptIndex"],
                cancellationToken))
            return;

        await using (var deleteResources = connection.CreateCommand())
        {
            deleteResources.Transaction = transaction;
            deleteResources.CommandText = "DELETE FROM ModGodotResourceIndex WHERE GameId = $gameId;";
            deleteResources.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await deleteResources.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var deleteScripts = connection.CreateCommand())
        {
            deleteScripts.Transaction = transaction;
            deleteScripts.CommandText = "DELETE FROM ModGodotScriptIndex WHERE GameId = $gameId;";
            deleteScripts.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await deleteScripts.ExecuteNonQueryAsync(cancellationToken);
        }

        var resources = new List<(ModRow Mod, GodotResource Resource)>();
        var scripts = new List<(ModRow Mod, GodotScriptInteraction Script)>();

        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isGodot = mod.Identity?.Engine.Contains("Godot", StringComparison.OrdinalIgnoreCase) == true
                || mod.ModType.Contains("Godot", StringComparison.OrdinalIgnoreCase);
            if (!isGodot)
                continue;

            await AddGodotResourcesAsync(
                mod,
                mod.ArchivePath,
                resources,
                scripts,
                cancellationToken,
                includeNestedPck);
        }

        if (includeNestedPck)
        {
            resources = ConsolidatePreviewResources(
                resources, resource => resource.ResourcePath, resource => resource.Sha256,
                resource => resource with { Sha256 = null, AnalysisStatus = ModConflictState.Unknown });
        }

        foreach (var item in resources)
        {
            await PersistGodotResourceAsync(
                connection,
                transaction,
                gameId,
                item.Mod.Id,
                item.Resource,
                cancellationToken);
        }
        foreach (var item in scripts)
        {
            await PersistGodotScriptAsync(
                connection,
                transaction,
                gameId,
                item.Mod.Id,
                item.Script,
                cancellationToken);
        }

        await DetectGodotResourceConflictsAsync(
            connection,
            transaction,
            gameId,
            resources,
            mods,
            cancellationToken);
        await DetectGodotScriptConflictsAsync(
            connection,
            transaction,
            gameId,
            scripts,
            mods,
            cancellationToken);
    }

    private static List<(ModRow Mod, T Resource)> ConsolidatePreviewResources<T>(
        IEnumerable<(ModRow Mod, T Resource)> resources,
        Func<T, string> resourcePath,
        Func<T, string?> sha256,
        Func<T, T> markUnknown)
    {
        return resources
            .GroupBy(item => (item.Mod.Id, Path: resourcePath(item.Resource).ToUpperInvariant()))
            .Select(group =>
            {
                var first = group.First();
                return group.Select(item => sha256(item.Resource))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any()
                    ? (first.Mod, markUnknown(first.Resource))
                    : first;
            }).ToList();
    }

    private static async Task AddGodotResourcesAsync(
        ModRow mod,
        string? archivePath,
        ICollection<(ModRow Mod, GodotResource Resource)> resources,
        ICollection<(ModRow Mod, GodotScriptInteraction Script)> scripts,
        CancellationToken cancellationToken,
        bool includeNestedPck)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return;

        var extension = Path.GetExtension(archivePath);
        if (extension.Equals(".pck", StringComparison.OrdinalIgnoreCase))
        {
            await ReadPckAsync(mod, archivePath, resources, scripts, cancellationToken);
            return;
        }

        try
        {
            using var archive = extension.ToLowerInvariant() switch
            {
                ".rar" => RarArchive.OpenArchive(archivePath),
                ".7z" => SevenZipArchive.OpenArchive(archivePath),
                _ => ZipArchive.OpenArchive(archivePath)
            };

            var inspected = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsDirectory
                    || string.IsNullOrWhiteSpace(entry.Key)
                    || inspected >= 5000)
                    continue;

                var relative = entry.Key.Replace('\\', '/').TrimStart('/');
                var fileName = Path.GetFileName(relative);
                var entryExtension = Path.GetExtension(relative);
                var isPck = entryExtension.Equals(".pck", StringComparison.OrdinalIgnoreCase);
                if (isPck && !includeNestedPck)
                    continue;
                if (!isPck && !IsGodotResourceExtension(entryExtension)
                    && !fileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                    && !entryExtension.Equals(".gd", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    using var stream = entry.OpenEntryStream();
                    if (entry.Size > MaximumGodotArchiveEntryBytes)
                    {
                        resources.Add((mod, new GodotResource(
                            archivePath,
                            isPck ? $"pck://{relative}" : $"res://{relative}",
                            GetGodotResourceType(entryExtension),
                            entry.Size,
                            null,
                            null,
                            ModConflictState.Unknown)));
                        inspected++;
                        continue;
                    }
                    var bytes = await ReadBoundedBytesAsync(
                        stream, MaximumGodotArchiveEntryBytes, cancellationToken);

                    if (isPck)
                    {
                        using var pckStream = new MemoryStream(bytes, writable: false);
                        await ReadPckAsync(
                            mod, $"{archivePath}!/{relative}", resources, scripts, cancellationToken, pckStream);
                        inspected++;
                        continue;
                    }

                    var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    var resourcePath = $"res://{relative}";
                    resources.Add((mod, new GodotResource(
                        archivePath,
                        resourcePath,
                        GetGodotResourceType(entryExtension),
                        bytes.Length,
                        sha,
                        null,
                        ModConflictState.NoConflict)));

                    if (entryExtension.Equals(".gd", StringComparison.OrdinalIgnoreCase))
                        ParseGodotScript(mod, archivePath, resourcePath, bytes, scripts);
                    if (fileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                        ParseGodotManifest(mod, archivePath, bytes, scripts);
                    inspected++;
                }
                catch (Exception exception) when (
                    exception is IOException
                    or InvalidDataException
                    or ArchiveException)
                {
                    resources.Add((mod, new GodotResource(
                        archivePath, isPck ? $"pck://{relative}" : $"res://{relative}",
                        GetGodotResourceType(entryExtension),
                        entry.Size, null, null, ModConflictState.Unknown)));
                    inspected++;
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or ArchiveException)
        {
        }
    }

    private static async Task ReadPckAsync(
        ModRow mod,
        string pckPath,
        ICollection<(ModRow Mod, GodotResource Resource)> resources,
        ICollection<(ModRow Mod, GodotScriptInteraction Script)> scripts,
        CancellationToken cancellationToken,
        Stream? inputStream = null)
    {
        try
        {
            await using var fileStream = inputStream is null
                ? new FileStream(
                    pckPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan)
                : null;
            var stream = inputStream ?? fileStream
                ?? throw new InvalidOperationException("Brakuje strumienia PCK.");
            var initialResourceCount = resources.Count;
            if (stream.Length < 36)
            {
                resources.Add((mod, new GodotResource(
                    pckPath, "pck://", "Unknown", stream.Length, null, null,
                    ModConflictState.Unknown)));
                return;
            }

            var header = new byte[32];
            if (await stream.ReadAsync(header, cancellationToken) != header.Length
                || !header.AsSpan(0, 4).SequenceEqual("GDPC"u8))
            {
                resources.Add((mod, new GodotResource(
                    pckPath, "pck://", "Unknown", stream.Length, null, null,
                    ModConflictState.Unknown)));
                return;
            }

            var format = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            var major = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            var minor = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
            var patch = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
            var formatVersion = $"Godot {major}.{minor}.{patch}; PCK {format}";
            if (major is not (3 or 4) || format is > 16)
            {
                resources.Add((mod, new GodotResource(
                    pckPath, "pck://", "Unknown", stream.Length, null, formatVersion,
                    ModConflictState.Unknown)));
                return;
            }

            var count = 0;
            var countPosition = 32L;
            foreach (var candidate in new[] { 32L, 36L, 40L, 48L, 64L })
            {
                if (candidate + 4 > stream.Length)
                    continue;
                stream.Position = candidate;
                var countBytes = new byte[4];
                if (await stream.ReadAsync(countBytes, cancellationToken) != 4)
                    continue;
                var candidateCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(countBytes));
                if (candidateCount is >= 1 and <= 100000)
                {
                    count = candidateCount;
                    countPosition = candidate + 4;
                    break;
                }
            }
            if (count is < 1 or > 100000)
            {
                resources.Add((mod, new GodotResource(
                    pckPath, "pck://", "Unknown", stream.Length, null, formatVersion,
                    ModConflictState.Unknown)));
                return;
            }

            stream.Position = countPosition;
            var position = stream.Position;
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stream.Position + 4 > stream.Length)
                    break;
                var pathLengthBytes = new byte[4];
                if (await stream.ReadAsync(pathLengthBytes, cancellationToken) != 4)
                    break;
                var pathLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(pathLengthBytes));
                if (pathLength is < 1 or > 4096 || stream.Position + pathLength + 36 > stream.Length)
                    break;

                var pathBytes = new byte[pathLength];
                if (await stream.ReadAsync(pathBytes, cancellationToken) != pathLength)
                    break;
                var resourcePath = Encoding.UTF8.GetString(pathBytes).Replace('\\', '/');
                if (!resourcePath.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
                    resourcePath = $"res://{resourcePath.TrimStart('/')}";

                var entry = new byte[36];
                if (await stream.ReadAsync(entry, cancellationToken) != entry.Length)
                    break;
                var offset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(entry[..8]));
                var size = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(entry[8..16]));
                var md5Available = entry[16..32].ContainsAnyExcept((byte)0);
                var extension = Path.GetExtension(resourcePath);
                string? sha = null;

                if (size is >= 0 and <= 16 * 1024 * 1024
                    && offset >= 0
                    && offset + size <= stream.Length)
                {
                    var previous = stream.Position;
                    stream.Position = offset;
                    var content = new byte[checked((int)size)];
                    if (await stream.ReadAsync(content, cancellationToken) == content.Length)
                        sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
                    stream.Position = previous;
                }

                resources.Add((mod, new GodotResource(
                    pckPath,
                    resourcePath,
                    GetGodotResourceType(extension),
                    size,
                    sha,
                    formatVersion,
                    sha is null && md5Available
                        ? ModConflictState.PotentialConflict
                        : sha is null
                            ? ModConflictState.Unknown
                            : ModConflictState.NoConflict)));

                if (extension.Equals(".gd", StringComparison.OrdinalIgnoreCase)
                    && sha is not null
                    && size <= 4 * 1024 * 1024)
                {
                    var previous = stream.Position;
                    stream.Position = offset;
                    var content = new byte[checked((int)size)];
                    if (await stream.ReadAsync(content, cancellationToken) == content.Length)
                        ParseGodotScript(mod, pckPath, resourcePath, content, scripts);
                    stream.Position = previous;
                }
            }

            var foundResPath = resources.Skip(initialResourceCount).Any(item =>
                item.Mod.Id == mod.Id
                && item.Resource.ResourcePath.StartsWith("res://", StringComparison.OrdinalIgnoreCase));
            if (!foundResPath)
            {
                await ScanPckResourcePathsAsync(
                    stream,
                    mod,
                    pckPath,
                    formatVersion,
                    resources,
                    cancellationToken);
            }

            var foundFallbackPath = resources.Skip(initialResourceCount).Any(item =>
                item.Mod.Id == mod.Id
                && item.Resource.ResourcePath.StartsWith("res://", StringComparison.OrdinalIgnoreCase));
            if (!foundFallbackPath && position == stream.Position)
                resources.Add((mod, new GodotResource(
                    pckPath, "pck://", "Unknown", stream.Length, null, formatVersion,
                    ModConflictState.Unknown)));
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or OverflowException)
        {
            resources.Add((mod, new GodotResource(
                pckPath, "pck://", "Unknown", 0, null, null,
                ModConflictState.Unknown)));
        }
    }

    private static async Task ScanPckResourcePathsAsync(
        Stream stream,
        ModRow mod,
        string pckPath,
        string formatVersion,
        ICollection<(ModRow Mod, GodotResource Resource)> resources,
        CancellationToken cancellationToken)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        stream.Position = 0;
        var overlap = new byte[512];
        var overlapCount = 0;
        var buffer = new byte[64 * 1024];
        var scannedBytes = 0;
        var reachedLimit = false;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            scannedBytes += read;
            if (scannedBytes > MaximumPckFallbackBytes)
            {
                reachedLimit = true;
                break;
            }
            var combined = new byte[overlapCount + read];
            overlap.AsSpan(0, overlapCount).CopyTo(combined);
            buffer.AsSpan(0, read).CopyTo(combined.AsSpan(overlapCount));
            var text = Encoding.UTF8.GetString(combined);
            foreach (Match match in Regex.Matches(
                         text,
                         @"res://[A-Za-z0-9_.\/%\-]+",
                         RegexOptions.CultureInvariant | RegexOptions.IgnoreCase))
            {
                var resourcePath = match.Value.TrimEnd('.');
                if (found.Add(resourcePath))
                {
                    if (found.Count > MaximumPckFallbackPaths)
                    {
                        reachedLimit = true;
                        break;
                    }
                    var extension = Path.GetExtension(resourcePath);
                    resources.Add((mod, new GodotResource(
                        pckPath,
                        resourcePath,
                        GetGodotResourceType(extension),
                        0,
                        null,
                        formatVersion,
                        ModConflictState.Unknown)));
                }
            }
            overlapCount = Math.Min(overlap.Length, combined.Length);
            combined.AsSpan(combined.Length - overlapCount).CopyTo(overlap);
        }
        if (reachedLimit)
        {
            resources.Add((mod, new GodotResource(
                pckPath,
                "pck://analysis-limited",
                "Unknown",
                0,
                null,
                formatVersion,
                ModConflictState.Unknown)));
        }
    }

    private static bool IsGodotResourceExtension(string extension) =>
        extension.Equals(".tscn", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".scn", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".tres", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".res", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".glb", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".obj", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".shader", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".gdshader", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".godot", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".tres", StringComparison.OrdinalIgnoreCase);

    private static string GetGodotResourceType(string extension) => extension.ToLowerInvariant() switch
    {
        ".tscn" or ".scn" => "Scene",
        ".tres" or ".res" => "Resource",
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".svg" => "Texture",
        ".glb" or ".gltf" or ".obj" => "Model",
        ".ogg" or ".wav" or ".mp3" => "Audio",
        ".shader" or ".gdshader" => "Shader",
        ".gd" => "Script",
        ".cfg" or ".godot" or ".json" => "Configuration",
        _ => "Unknown"
    };

    private static void ParseGodotScript(
        ModRow mod,
        string sourcePath,
        string scriptPath,
        byte[] bytes,
        ICollection<(ModRow Mod, GodotScriptInteraction Script)> scripts)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var targetClass = Regex.Match(
            text,
            @"(?m)^\s*extends\s+([A-Za-z_][A-Za-z0-9_]*(?:::[A-Za-z_][A-Za-z0-9_]*)?)",
            RegexOptions.CultureInvariant).Groups[1].Value;
        var functions = Regex.Matches(
            text,
            @"(?m)^\s*(?:static\s+)?func\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(",
            RegexOptions.CultureInvariant);
        foreach (Match function in functions)
        {
            scripts.Add((mod, new GodotScriptInteraction(
                scriptPath,
                function.Groups["name"].Value,
                "Override",
                string.IsNullOrWhiteSpace(targetClass) ? null : targetClass,
                sourcePath,
                ModConflictState.PotentialConflict)));
        }
    }

    private static void ParseGodotManifest(
        ModRow mod,
        string sourcePath,
        byte[] bytes,
        ICollection<(ModRow Mod, GodotScriptInteraction Script)> scripts)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return;
            foreach (var propertyName in new[]
                     {
                         "install_script_extension",
                         "install_script_hooks",
                         "incompatibilities",
                         "dependencies"
                     })
            {
                if (!document.RootElement.TryGetProperty(propertyName, out var property))
                    continue;
                if (property.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in property.EnumerateArray())
                    {
                        var raw = item.GetRawText();
                        scripts.Add((mod, new GodotScriptInteraction(
                            "manifest://" + propertyName,
                            propertyName,
                            propertyName.Contains("extension", StringComparison.OrdinalIgnoreCase)
                                ? "Extension"
                                : propertyName.Contains("hooks", StringComparison.OrdinalIgnoreCase)
                                    ? "Hook"
                                    : "Declaration",
                            raw,
                            sourcePath,
                            propertyName.Equals("incompatibilities", StringComparison.OrdinalIgnoreCase)
                                ? ModConflictState.DeclaredConflict
                                : ModConflictState.PotentialConflict)));
                    }
                }
            }
        }
        catch (JsonException) { }
    }

    private static async Task RefreshUnrealConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken,
        bool includeNestedPak = false)
    {
        if (!await TablesExistAsync(
                connection,
                transaction,
                ["ModUnrealResourceIndex"],
                cancellationToken))
            return;

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText =
                "DELETE FROM ModUnrealResourceIndex WHERE GameId = $gameId;";
            delete.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        var resources = new List<(ModRow Mod, UnrealResource Resource)>();
        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isUnreal = mod.Identity?.Engine.Contains("Unreal", StringComparison.OrdinalIgnoreCase) == true
                || mod.ModType.Contains("Unreal", StringComparison.OrdinalIgnoreCase)
                || mod.Identity?.Engine.Equals("UE", StringComparison.OrdinalIgnoreCase) == true;
            if (!isUnreal)
                continue;

            await AddUnrealResourcesAsync(
                mod,
                mod.ArchivePath,
                resources,
                cancellationToken,
                includeNestedPak);
        }

        var ambiguousResources = resources
            .GroupBy(item => (item.Mod.Id, Path: item.Resource.ResourcePath.ToUpperInvariant()))
            .Where(group => group.Select(item => item.Resource.Sha256)
                .Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            .Select(group => group.Key)
            .ToHashSet();
        resources = resources.Select(item =>
            ambiguousResources.Contains((item.Mod.Id, item.Resource.ResourcePath.ToUpperInvariant()))
                ? (item.Mod, item.Resource with { Sha256 = null, AnalysisStatus = ModConflictState.Unknown })
                : item).ToList();

        if (includeNestedPak)
        {
            resources = ConsolidatePreviewResources(
                resources, resource => resource.ResourcePath, resource => resource.Sha256,
                resource => resource with { Sha256 = null, AnalysisStatus = ModConflictState.Unknown });
        }

        foreach (var item in resources)
        {
            await PersistUnrealResourceAsync(
                connection,
                transaction,
                gameId,
                item.Mod.Id,
                item.Resource,
                cancellationToken);
        }

        await DetectUnrealAssetConflictsAsync(
            connection,
            transaction,
            gameId,
            resources,
            mods,
            cancellationToken);
    }

    private static async Task AddUnrealResourcesAsync(
        ModRow mod,
        string? archivePath,
        ICollection<(ModRow Mod, UnrealResource Resource)> resources,
        CancellationToken cancellationToken,
        bool includeNestedPak)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return;

        var extension = Path.GetExtension(archivePath).ToLowerInvariant();
        if (extension is ".pak")
        {
            await ReadPakAsync(mod, archivePath, resources, cancellationToken);
            return;
        }
        if (extension is ".utoc")
        {
            await ReadUtocAsync(mod, archivePath, resources, cancellationToken);
            return;
        }

        if (extension is not (".zip" or ".7z" or ".rar"))
            return;

        try
        {
            using var archive = extension switch
            {
                ".rar" => RarArchive.OpenArchive(archivePath),
                ".7z" => SevenZipArchive.OpenArchive(archivePath),
                _ => ZipArchive.OpenArchive(archivePath)
            };

            var previewEntries = includeNestedPak ? archive.Entries.Take(5001).ToArray() : [];
            var previewEntryLookup = previewEntries
                .Where(item => !item.IsDirectory && !string.IsNullOrWhiteSpace(item.Key))
                .ToLookup(item => item.Key!.Replace('\\', '/').TrimStart('/'), StringComparer.OrdinalIgnoreCase);
            var inspected = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsDirectory
                    || string.IsNullOrWhiteSpace(entry.Key)
                    || inspected >= 5000)
                    continue;

                var relative = entry.Key.Replace('\\', '/').TrimStart('/');
                var lower = relative.ToLowerInvariant();
                var entryExtension = Path.GetExtension(relative);
                if (!IsUnrealResourceExtension(entryExtension)
                    && !entryExtension.Equals(".ini", StringComparison.OrdinalIgnoreCase)
                    && !entryExtension.Equals(".uplugin", StringComparison.OrdinalIgnoreCase)
                    && !entryExtension.Equals(".pak", StringComparison.OrdinalIgnoreCase)
                    && !entryExtension.Equals(".utoc", StringComparison.OrdinalIgnoreCase)
                    && !entryExtension.Equals(".ucas", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (includeNestedPak && entryExtension.Equals(".ucas", StringComparison.OrdinalIgnoreCase))
                {
                    resources.Add((mod, new UnrealResource(
                        archivePath, $"io://{relative}", "Container", entry.Size, null,
                        "UCAS", "Niezweryfikowany kontener archiwum", null, ModConflictState.Unknown)));
                    inspected++;
                    continue;
                }

                try
                {
                    using var stream = entry.OpenEntryStream();
                    if (entry.Size > MaximumIndexedEntryBytes)
                    {
                        resources.Add((mod, new UnrealResource(
                            archivePath,
                            NormalizeUnrealResourcePath(relative),
                            "Unknown",
                            entry.Size,
                            null,
                            "Archive",
                            null,
                            null,
                            ModConflictState.Unknown)));
                        inspected++;
                        continue;
                    }
                    var bytes = await ReadBoundedBytesAsync(
                        stream, (int)MaximumIndexedEntryBytes, cancellationToken);

                    if (includeNestedPak && entryExtension.Equals(".pak", StringComparison.OrdinalIgnoreCase))
                    {
                        using var pakStream = new MemoryStream(bytes, writable: false);
                        await ReadPakAsync(
                            mod, $"{archivePath}!/{relative}", resources, cancellationToken, pakStream);
                        inspected++;
                        continue;
                    }

                    if (includeNestedPak && entryExtension.Equals(".utoc", StringComparison.OrdinalIgnoreCase))
                    {
                        var ucasRelative = relative[..^entryExtension.Length] + ".ucas";
                        var utocEntries = previewEntryLookup[relative].ToArray();
                        var ucasEntries = previewEntryLookup[ucasRelative].ToArray();
                        if (previewEntries.Length > 5000 || utocEntries.Length != 1
                            || ucasEntries.Length != 1 || bytes.Length < 64
                            || ucasEntries[0].Size > MaximumIndexedEntryBytes)
                        {
                            resources.Add((mod, new UnrealResource(
                                archivePath, $"io://{relative}", "Container", bytes.Length, null,
                                "UTOC", "Niepełna lub niejednoznaczna para IoStore", null,
                                ModConflictState.Unknown)));
                            inspected++;
                            continue;
                        }

                        stream.Dispose();
                        using var ucasStream = ucasEntries[0].OpenEntryStream();
                        var ucasBytes = await ReadBoundedBytesAsync(
                            ucasStream, (int)MaximumIndexedEntryBytes, cancellationToken);
                        if (ucasBytes.Length < 64)
                        {
                            resources.Add((mod, new UnrealResource(
                                archivePath, $"io://{relative}", "Container", bytes.Length, null,
                                "UTOC", "Niepełna para IoStore", null, ModConflictState.Unknown)));
                            inspected++;
                            continue;
                        }

                        var header = bytes.AsSpan(0, Math.Min(256, bytes.Length)).ToArray();
                        var paths = ExtractUnrealResourcePaths(header)
                            .Select(path => NormalizeMountedUnrealPath(null, path))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        if (paths.Length == 0)
                        {
                            resources.Add((mod, new UnrealResource(
                                archivePath, $"io://{relative}", "Container", bytes.Length, null,
                                "IoStore", "Niezweryfikowana para archiwum", null, ModConflictState.Unknown)));
                        }
                        foreach (var path in paths)
                        {
                            resources.Add((mod, new UnrealResource(
                                archivePath, path, GetUnrealResourceType(Path.GetExtension(path)),
                                ucasBytes.Length, null, "IoStore", "Niezweryfikowana para archiwum",
                                null, ModConflictState.Unknown)));
                        }
                        inspected++;
                        continue;
                    }

                    var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    if (entryExtension.Equals(".pak", StringComparison.OrdinalIgnoreCase)
                        || entryExtension.Equals(".utoc", StringComparison.OrdinalIgnoreCase)
                        || entryExtension.Equals(".ucas", StringComparison.OrdinalIgnoreCase))
                    {
                        resources.Add((mod, new UnrealResource(
                            archivePath,
                            $"io://{relative}",
                            "Container",
                            bytes.Length,
                            sha,
                            entryExtension.TrimStart('.').ToUpperInvariant(),
                            null,
                            null,
                            entryExtension.Equals(".pak", StringComparison.OrdinalIgnoreCase)
                                ? ModConflictState.Unknown
                                : ModConflictState.PotentialConflict)));
                        inspected++;
                        continue;
                    }

                    var resourcePath = NormalizeUnrealResourcePath(relative);
                    resources.Add((mod, new UnrealResource(
                        archivePath,
                        resourcePath,
                        GetUnrealResourceType(entryExtension),
                        bytes.Length,
                        sha,
                        "Archive",
                        null,
                        null,
                        ModConflictState.NoConflict)));

                    if (entryExtension.Equals(".uplugin", StringComparison.OrdinalIgnoreCase))
                        ParseUnrealPlugin(mod, archivePath, resourcePath, bytes, resources);
                    if (entryExtension.Equals(".ini", StringComparison.OrdinalIgnoreCase))
                        ParseUnrealIni(mod, archivePath, resourcePath, bytes, resources);
                    inspected++;
                }
                catch (Exception exception) when (
                    exception is IOException
                    or InvalidDataException
                    or UnauthorizedAccessException
                    or ArchiveException)
                {
                    resources.Add((mod, new UnrealResource(
                        archivePath,
                        $"io://{relative}",
                        "Unknown",
                        entry.Size,
                        null,
                        "Archive",
                        null,
                        null,
                        ModConflictState.Unknown)));
                    inspected++;
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or ArchiveException)
        {
        }
    }

    private static async Task ReadPakAsync(
        ModRow mod,
        string pakPath,
        ICollection<(ModRow Mod, UnrealResource Resource)> resources,
        CancellationToken cancellationToken,
        Stream? inputStream = null)
    {
        try
        {
            await using var fileStream = inputStream is null
                ? new FileStream(
                    pakPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan)
                : null;
            var stream = inputStream ?? fileStream
                ?? throw new InvalidOperationException("Brakuje strumienia PAK.");
            if (stream.Length < 44)
            {
                resources.Add((mod, new UnrealResource(
                    pakPath, "io://pak", "Unknown", stream.Length, null,
                    "PAK", null, null, ModConflictState.Unknown)));
                return;
            }

            stream.Position = stream.Length - 44;
            var footer = new byte[44];
            if (await stream.ReadAsync(footer, cancellationToken) != footer.Length)
                return;
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(0, 4));
            var version = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(4, 8));
            if (magic != 0x5A6F12E1)
            {
                resources.Add((mod, new UnrealResource(
                    pakPath, "io://pak", "Unknown", stream.Length, null,
                    "PAK", "Unsupported", null, ModConflictState.Unknown)));
                return;
            }

            var indexOffset = BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(8, 16));
            var indexSize = BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(16, 24));
            if (indexOffset > (ulong)stream.Length
                || indexSize > 128 * 1024 * 1024
                || indexOffset + indexSize > (ulong)stream.Length)
            {
                resources.Add((mod, new UnrealResource(
                    pakPath, "io://pak", "Unknown", stream.Length, null,
                    "PAK", $"UE PAK version {version}", null,
                    ModConflictState.Unknown)));
                return;
            }

            stream.Position = checked((long)indexOffset);
            var index = new byte[checked((int)indexSize)];
            if (await stream.ReadAsync(index, cancellationToken) != index.Length)
                return;

            var mountPoint = ReadUnrealMountPoint(index);
            var paths = ExtractUnrealResourcePaths(index);
            if (paths.Count == 0)
            {
                resources.Add((mod, new UnrealResource(
                    pakPath,
                    "io://pak",
                    "Container",
                    stream.Length,
                    null,
                    "PAK",
                    $"UE PAK version {version}",
                    mountPoint,
                    ModConflictState.Unknown)));
                return;
            }

            foreach (var path in paths)
            {
                var extension = Path.GetExtension(path);
                var normalized = NormalizeMountedUnrealPath(mountPoint, path);
                resources.Add((mod, new UnrealResource(
                    pakPath,
                    normalized,
                    GetUnrealResourceType(extension),
                    0,
                    null,
                    "PAK",
                    $"UE PAK version {version}",
                    mountPoint,
                    ModConflictState.Unknown)));
            }
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or OverflowException)
        {
            resources.Add((mod, new UnrealResource(
                pakPath, "io://pak", "Unknown", 0, null,
                "PAK", null, null, ModConflictState.Unknown)));
        }
    }

    private static async Task ReadUtocAsync(
        ModRow mod,
        string utocPath,
        ICollection<(ModRow Mod, UnrealResource Resource)> resources,
        CancellationToken cancellationToken)
    {
        var stem = Path.Combine(
            Path.GetDirectoryName(utocPath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(utocPath));
        var ucasPath = stem + ".ucas";
        var pakPath = stem + ".pak";
        if (!File.Exists(ucasPath))
        {
            resources.Add((mod, new UnrealResource(
                utocPath, "io://iotoc/" + Path.GetFileName(utocPath),
                "Container", new FileInfo(utocPath).Length, null,
                "UTOC", null, null, ModConflictState.Unknown)));
            return;
        }

        var utocInfo = new FileInfo(utocPath);
        var ucasInfo = new FileInfo(ucasPath);
        if (utocInfo.Length < 64 || ucasInfo.Length < 64)
        {
            resources.Add((mod, new UnrealResource(
                utocPath, "io://iotoc/" + Path.GetFileName(utocPath),
                "Container", utocInfo.Length, null,
                "UTOC", "Incomplete container", null,
                ModConflictState.Unknown)));
            return;
        }

        List<string> paths;
        try
        {
            await using var stream = File.OpenRead(utocPath);
            var header = new byte[Math.Min(256, utocInfo.Length)];
            if (await stream.ReadAsync(header, cancellationToken) != header.Length)
                return;
            paths = ExtractUnrealResourcePaths(header);
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException)
        {
            resources.Add((mod, new UnrealResource(
                utocPath, "io://iotoc/" + Path.GetFileName(utocPath),
                "Container", utocInfo.Length, null,
                "UTOC", "Unreadable container", null,
                ModConflictState.Unknown)));
            return;
        }
        if (paths.Count == 0)
        {
            paths.Add("io://iotoc/" + Path.GetFileNameWithoutExtension(utocPath));
        }

        foreach (var path in paths)
        {
            resources.Add((mod, new UnrealResource(
                utocPath,
                path,
                path.StartsWith("io://", StringComparison.OrdinalIgnoreCase)
                    ? "Container"
                    : GetUnrealResourceType(Path.GetExtension(path)),
                ucasInfo.Length,
                null,
                "IoStore",
                "UTOC/UCAS",
                null,
                path.StartsWith("io://", StringComparison.OrdinalIgnoreCase)
                    ? ModConflictState.Unknown
                    : ModConflictState.PotentialConflict)));
        }
    }

    private static async Task PersistUnrealResourceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        Guid modId,
        UnrealResource resource,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModUnrealResourceIndex
                (GameId, ModId, SourcePath, ResourcePath, ResourceType, Size, Sha256,
                 PackageKind, FormatVersion, MountPoint, AnalysisStatus, IndexedAt)
            VALUES
                ($gameId, $modId, $sourcePath, $resourcePath, $resourceType, $size, $sha256,
                 $packageKind, $formatVersion, $mountPoint, $analysisStatus, $indexedAt)
            ON CONFLICT(GameId, ModId, ResourcePath, SourcePath) DO UPDATE SET
                ResourceType = excluded.ResourceType,
                Size = excluded.Size,
                Sha256 = excluded.Sha256,
                PackageKind = excluded.PackageKind,
                FormatVersion = excluded.FormatVersion,
                MountPoint = excluded.MountPoint,
                AnalysisStatus = excluded.AnalysisStatus,
                IndexedAt = excluded.IndexedAt;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        command.Parameters.AddWithValue("$sourcePath", resource.SourcePath);
        command.Parameters.AddWithValue("$resourcePath", resource.ResourcePath);
        command.Parameters.AddWithValue("$resourceType", resource.ResourceType);
        command.Parameters.AddWithValue("$size", resource.Size);
        command.Parameters.AddWithValue("$sha256", (object?)resource.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$packageKind", resource.PackageKind);
        command.Parameters.AddWithValue("$formatVersion", (object?)resource.FormatVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$mountPoint", (object?)resource.MountPoint ?? DBNull.Value);
        command.Parameters.AddWithValue("$analysisStatus", resource.AnalysisStatus.ToString());
        command.Parameters.AddWithValue("$indexedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RefreshUnityConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken)
    {
        if (!await TablesExistAsync(
                connection,
                transaction,
                ["ModUnityAssemblyIndex", "ModUnityHarmonyIndex", "ModUnityAssetIndex"],
                cancellationToken))
            return;

        foreach (var table in new[] {
                     "ModUnityAssemblyIndex",
                     "ModUnityHarmonyIndex",
                     "ModUnityAssetIndex" })
        {
            await using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = $"DELETE FROM {table} WHERE GameId = $gameId;";
            delete.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        var assemblies = new List<(ModRow Mod, UnityAssembly Assembly)>();
        var patches = new List<(ModRow Mod, UnityHarmonyPatch Patch)>();
        var assets = new List<(ModRow Mod, UnityAsset Asset)>();

        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isUnity = mod.Identity?.Engine.Contains("Unity", StringComparison.OrdinalIgnoreCase) == true
                || mod.Identity?.Engine.Equals("UN", StringComparison.OrdinalIgnoreCase) == true
                || mod.ModType.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
                || mod.ModType.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase);
            if (!isUnity)
                continue;

            await AddUnityResourcesAsync(
                mod,
                mod.ArchivePath,
                assemblies,
                patches,
                assets,
                cancellationToken);
        }

        foreach (var item in assemblies)
            await PersistUnityAssemblyAsync(connection, transaction, gameId, item.Mod.Id, item.Assembly, cancellationToken);
        foreach (var item in patches)
            await PersistUnityHarmonyAsync(connection, transaction, gameId, item.Mod.Id, item.Patch, cancellationToken);
        foreach (var item in assets)
            await PersistUnityAssetAsync(connection, transaction, gameId, item.Mod.Id, item.Asset, cancellationToken);

        await DetectUnityAssemblyConflictsAsync(
            connection, transaction, gameId, assemblies, mods, cancellationToken);
        await DetectUnityHarmonyConflictsAsync(
            connection, transaction, gameId, patches, mods, cancellationToken);
        await DetectUnityAssetConflictsAsync(
            connection, transaction, gameId, assets, mods, cancellationToken);
    }

    private static async Task AddUnityResourcesAsync(
        ModRow mod,
        string? archivePath,
        ICollection<(ModRow Mod, UnityAssembly Assembly)> assemblies,
        ICollection<(ModRow Mod, UnityHarmonyPatch Patch)> patches,
        ICollection<(ModRow Mod, UnityAsset Asset)> assets,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return;

        var extension = Path.GetExtension(archivePath).ToLowerInvariant();
        if (extension is not (".zip" or ".7z" or ".rar"))
        {
            await IndexUnityFileAsync(
                mod,
                archivePath,
                assemblies,
                patches,
                assets,
                cancellationToken);
            return;
        }

        try
        {
            using var archive = extension switch
            {
                ".rar" => RarArchive.OpenArchive(archivePath),
                ".7z" => SevenZipArchive.OpenArchive(archivePath),
                _ => ZipArchive.OpenArchive(archivePath)
            };

            var inspected = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsDirectory
                    || string.IsNullOrWhiteSpace(entry.Key)
                    || inspected >= 5000)
                    continue;

                var relative = entry.Key.Replace('\\', '/').TrimStart('/');
                var entryExtension = Path.GetExtension(relative);
                if (entryExtension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                    && IsUnityFrameworkAssemblyPath(relative))
                {
                    inspected++;
                    continue;
                }
                if (IsUnityPackageMetadataPath(relative))
                {
                    inspected++;
                    continue;
                }
                if (entryExtension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (entry.Size <= 0 || entry.Size > MaximumIndexedEntryBytes)
                        {
                            assemblies.Add((mod, new UnityAssembly(
                                $"{NormalizeSource(archivePath)}!/{relative}",
                                Path.GetFileNameWithoutExtension(relative),
                                null,
                                null,
                                null,
                                null,
                                null,
                                null,
                                ModConflictState.Unknown)));
                            inspected++;
                            continue;
                        }
                        using var stream = entry.OpenEntryStream();
                        var bytes = await ReadBoundedBytesAsync(
                            stream, (int)MaximumIndexedEntryBytes, cancellationToken);
                        await IndexUnityAssemblyBytesAsync(
                            mod,
                            $"{NormalizeSource(archivePath)}!/{relative}",
                            bytes,
                            assemblies,
                            patches,
                            cancellationToken);
                    }
                    catch (Exception exception) when (
                        exception is IOException
                        or InvalidDataException
                        or BadImageFormatException
                        or ArchiveException)
                    {
                        assemblies.Add((mod, new UnityAssembly(
                            $"{NormalizeSource(archivePath)}!/{relative}",
                            Path.GetFileNameWithoutExtension(relative),
                            null,
                            null,
                            null,
                            null,
                            null,
                            null,
                            ModConflictState.Unknown)));
                    }
                    inspected++;
                    continue;
                }

                if (IsUnityAssetExtension(entryExtension)
                    || entryExtension.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
                    || entryExtension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                    || entryExtension.Equals(".ini", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var stream = entry.OpenEntryStream();
                        if (entry.Size > MaximumIndexedEntryBytes)
                        {
                            assets.Add((mod, new UnityAsset(
                                $"{NormalizeSource(archivePath)}!/{relative}",
                                NormalizeUnityAssetPath(relative),
                                "Unknown",
                                entry.Size,
                                null,
                                ModConflictState.Unknown)));
                            inspected++;
                            continue;
                        }
                        var bytes = await ReadBoundedBytesAsync(
                            stream, (int)MaximumIndexedEntryBytes, cancellationToken);
                        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                        assets.Add((mod, new UnityAsset(
                            $"{NormalizeSource(archivePath)}!/{relative}",
                            NormalizeUnityAssetPath(relative),
                            GetUnityAssetType(entryExtension),
                            bytes.Length,
                            sha,
                            ModConflictState.NoConflict)));
                        if (entryExtension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                            || entryExtension.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
                            || entryExtension.Equals(".ini", StringComparison.OrdinalIgnoreCase))
                        {
                            ParseUnityConfig(
                                mod,
                                $"{NormalizeSource(archivePath)}!/{relative}",
                                NormalizeUnityAssetPath(relative),
                                bytes,
                                assets);
                        }
                    }
                    catch (Exception exception) when (
                        exception is IOException
                        or InvalidDataException
                        or ArchiveException)
                    {
                        assets.Add((mod, new UnityAsset(
                            $"{NormalizeSource(archivePath)}!/{relative}",
                            NormalizeUnityAssetPath(relative),
                            "Unknown",
                            entry.Size,
                            null,
                            ModConflictState.Unknown)));
                    }
                    inspected++;
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or ArchiveException)
        {
        }
    }

    private static async Task IndexUnityFileAsync(
        ModRow mod,
        string filePath,
        ICollection<(ModRow Mod, UnityAssembly Assembly)> assemblies,
        ICollection<(ModRow Mod, UnityHarmonyPatch Patch)> patches,
        ICollection<(ModRow Mod, UnityAsset Asset)> assets,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(filePath);
        if (extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            if (IsUnityFrameworkAssemblyPath(filePath))
                return;
            try
            {
                await using var stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > MaximumIndexedEntryBytes)
                    throw new InvalidDataException("Przekroczono limit indeksowanego pliku.");
                var bytes = await ReadBoundedBytesAsync(
                    stream, (int)MaximumIndexedEntryBytes, cancellationToken);
                await IndexUnityAssemblyBytesAsync(
                    mod,
                    NormalizeSource(filePath),
                    bytes,
                    assemblies,
                    patches,
                    cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or BadImageFormatException)
            {
                assemblies.Add((mod, new UnityAssembly(
                    NormalizeSource(filePath),
                    Path.GetFileNameWithoutExtension(filePath),
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    ModConflictState.Unknown)));
            }
        }
        else if (IsUnityAssetExtension(extension)
            || extension.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ini", StringComparison.OrdinalIgnoreCase))
        {
            if (IsUnityPackageMetadataPath(filePath))
                return;
            long size = 0;
            try
            {
                await using var stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                size = stream.Length;
                if (size > MaximumIndexedEntryBytes)
                    throw new InvalidDataException("Przekroczono limit indeksowanego pliku.");
                var bytes = await ReadBoundedBytesAsync(
                    stream, (int)MaximumIndexedEntryBytes, cancellationToken);
                var relative = NormalizeUnityAssetPath(Path.GetFileName(filePath));
                var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                assets.Add((mod, new UnityAsset(
                    NormalizeSource(filePath),
                    relative,
                    GetUnityAssetType(extension),
                    bytes.Length,
                    sha,
                    ModConflictState.NoConflict)));
                if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".ini", StringComparison.OrdinalIgnoreCase))
                {
                    ParseUnityConfig(mod, NormalizeSource(filePath), relative, bytes, assets);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                assets.Add((mod, new UnityAsset(
                    NormalizeSource(filePath), NormalizeUnityAssetPath(Path.GetFileName(filePath)),
                    "Unknown", size, null, ModConflictState.Unknown)));
            }
        }
    }

    private static async Task IndexUnityAssemblyBytesAsync(
        ModRow mod,
        string sourcePath,
        byte[] bytes,
        ICollection<(ModRow Mod, UnityAssembly Assembly)> assemblies,
        ICollection<(ModRow Mod, UnityHarmonyPatch Patch)> patches,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string? assemblyName = null;
        string? assemblyVersion = null;
        var references = new List<(string Name, Version Version)>();
        string? architecture = null;

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var pe = new PEReader(stream);
            architecture = pe.PEHeaders.PEHeader?.Magic switch
            {
                PEMagic.PE32 => "x86",
                PEMagic.PE32Plus => "x64",
                _ => "AnyCPU"
            };
            if (pe.HasMetadata)
            {
                var metadata = pe.GetMetadataReader();
                if (metadata.IsAssembly)
                {
                    var definition = metadata.GetAssemblyDefinition();
                    assemblyName = metadata.GetString(definition.Name);
                    assemblyVersion = definition.Version.ToString();
                    foreach (var handle in metadata.AssemblyReferences)
                    {
                        var reference = metadata.GetAssemblyReference(handle);
                        references.Add((
                            metadata.GetString(reference.Name),
                            reference.Version));
                    }
                }

                var typeNames = metadata.TypeDefinitions
                    .Select(handle => metadata.GetTypeDefinition(handle))
                    .Select(definition => metadata.GetString(definition.Name))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var hasHarmony = references.Any(reference =>
                    reference.Name.StartsWith("0Harmony", StringComparison.OrdinalIgnoreCase)
                    || reference.Name.Contains("Harmony", StringComparison.OrdinalIgnoreCase))
                    || typeNames.Any(name =>
                        name.Contains("HarmonyPatch", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("HarmonyPrefix", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("HarmonyPostfix", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("HarmonyTranspiler", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("HarmonyFinalizer", StringComparison.OrdinalIgnoreCase));
                if (hasHarmony)
                {
                    var patchKinds = new[]
                    {
                        "HarmonyPrefix",
                        "HarmonyPostfix",
                        "HarmonyTranspiler",
                        "HarmonyFinalizer",
                        "HarmonyPatch"
                    };
                    foreach (var patchKind in patchKinds)
                    {
                        patches.Add((mod, new UnityHarmonyPatch(
                            sourcePath,
                            null,
                            null,
                            null,
                            patchKind,
                            null,
                            [],
                            [],
                            ModConflictState.PotentialConflict)));
                        break;
                    }
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or BadImageFormatException
            or InvalidOperationException)
        {
            assemblies.Add((mod, new UnityAssembly(
                sourcePath,
                Path.GetFileNameWithoutExtension(sourcePath),
                null,
                null,
                sha,
                null,
                null,
                null,
                ModConflictState.Unknown)));
            return;
        }

        var runtime = references.Any(reference =>
            reference.Name.StartsWith("Il2CppInterop", StringComparison.OrdinalIgnoreCase)
            || reference.Name.Equals("Il2CppInterop.Runtime", StringComparison.OrdinalIgnoreCase))
            ? "IL2CPP"
            : references.Any(reference =>
                reference.Name.Equals("UnityEngine", StringComparison.OrdinalIgnoreCase))
                ? "Mono"
                : null;
        var loader = references.Any(reference =>
            reference.Name.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase))
            ? "BepInEx"
            : references.Any(reference =>
                reference.Name.Equals("MelonLoader", StringComparison.OrdinalIgnoreCase))
                ? "MelonLoader"
                : null;
        var pluginId = assemblyName;

        assemblies.Add((mod, new UnityAssembly(
            sourcePath,
            assemblyName ?? Path.GetFileNameWithoutExtension(sourcePath),
            assemblyVersion,
            pluginId,
            sha,
            runtime,
            loader,
            architecture,
            assemblyName is null
                ? ModConflictState.Unknown
                : ModConflictState.NoConflict)));
    }

    private static void ParseUnityConfig(
        ModRow mod,
        string sourcePath,
        string assetPath,
        byte[] bytes,
        ICollection<(ModRow Mod, UnityAsset Asset)> assets)
    {
        try
        {
            var text = Encoding.UTF8.GetString(bytes);
            var extension = Path.GetExtension(assetPath);
            if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var document = JsonDocument.Parse(bytes);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        assets.Add((mod, new UnityAsset(
                            sourcePath,
                            $"config://{assetPath}/{property.Name}",
                            "Config",
                            bytes.Length,
                            Convert.ToHexString(SHA256.HashData(
                                Encoding.UTF8.GetBytes(property.Name + "=" + property.Value.GetRawText()))).ToLowerInvariant(),
                            ModConflictState.PotentialConflict)));
                    }
                }
            }
            else
            {
                var section = "Default";
                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    var sectionMatch = Regex.Match(line, @"^\[([^\]]+)\]");
                    if (sectionMatch.Success)
                    {
                        section = sectionMatch.Groups[1].Value;
                        continue;
                    }
                    var equals = line.IndexOf('=');
                    if (equals <= 0)
                        continue;
                    var key = line[..equals].Trim();
                    var value = line[(equals + 1)..].Trim();
                    assets.Add((mod, new UnityAsset(
                        sourcePath,
                        $"config://{assetPath}/{section}/{key}",
                        "Config",
                        bytes.Length,
                        Convert.ToHexString(SHA256.HashData(
                            Encoding.UTF8.GetBytes(section + "|" + key + "|" + value))).ToLowerInvariant(),
                        ModConflictState.PotentialConflict)));
                }
            }
        }
        catch (Exception exception) when (
            exception is JsonException or DecoderFallbackException)
        {
        }
    }

    private static async Task PersistUnityAssemblyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        Guid modId,
        UnityAssembly assembly,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModUnityAssemblyIndex
                (GameId, ModId, SourcePath, AssemblyName, AssemblyVersion, PluginId, Sha256,
                 Runtime, Loader, Architecture, AnalysisStatus, IndexedAt)
            VALUES
                ($gameId, $modId, $sourcePath, $assemblyName, $assemblyVersion, $pluginId, $sha256,
                 $runtime, $loader, $architecture, $analysisStatus, $indexedAt)
            ON CONFLICT(GameId, ModId, SourcePath, AssemblyName) DO UPDATE SET
                AssemblyVersion = excluded.AssemblyVersion,
                PluginId = excluded.PluginId,
                Sha256 = excluded.Sha256,
                Runtime = excluded.Runtime,
                Loader = excluded.Loader,
                Architecture = excluded.Architecture,
                AnalysisStatus = excluded.AnalysisStatus,
                IndexedAt = excluded.IndexedAt;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        command.Parameters.AddWithValue("$sourcePath", assembly.SourcePath);
        command.Parameters.AddWithValue("$assemblyName", assembly.AssemblyName);
        command.Parameters.AddWithValue("$assemblyVersion", (object?)assembly.AssemblyVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$pluginId", (object?)assembly.PluginId ?? DBNull.Value);
        command.Parameters.AddWithValue("$sha256", (object?)assembly.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$runtime", (object?)assembly.Runtime ?? DBNull.Value);
        command.Parameters.AddWithValue("$loader", (object?)assembly.Loader ?? DBNull.Value);
        command.Parameters.AddWithValue("$architecture", (object?)assembly.Architecture ?? DBNull.Value);
        command.Parameters.AddWithValue("$analysisStatus", assembly.AnalysisStatus.ToString());
        command.Parameters.AddWithValue("$indexedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task PersistUnityHarmonyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        Guid modId,
        UnityHarmonyPatch patch,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModUnityHarmonyIndex
                (GameId, ModId, SourcePath, TargetType, TargetMethod, Signature, PatchKind,
                 Priority, BeforeJson, AfterJson, AnalysisStatus, IndexedAt)
            VALUES
                ($gameId, $modId, $sourcePath, $targetType, $targetMethod, $signature, $patchKind,
                 $priority, $beforeJson, $afterJson, $analysisStatus, $indexedAt)
            ON CONFLICT(GameId, ModId, SourcePath, TargetType, TargetMethod, PatchKind) DO UPDATE SET
                Signature = excluded.Signature,
                Priority = excluded.Priority,
                BeforeJson = excluded.BeforeJson,
                AfterJson = excluded.AfterJson,
                AnalysisStatus = excluded.AnalysisStatus,
                IndexedAt = excluded.IndexedAt;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        command.Parameters.AddWithValue("$sourcePath", patch.SourcePath);
        command.Parameters.AddWithValue("$targetType", (object?)patch.TargetType ?? DBNull.Value);
        command.Parameters.AddWithValue("$targetMethod", (object?)patch.TargetMethod ?? DBNull.Value);
        command.Parameters.AddWithValue("$signature", (object?)patch.Signature ?? DBNull.Value);
        command.Parameters.AddWithValue("$patchKind", patch.PatchKind);
        command.Parameters.AddWithValue("$priority", (object?)patch.Priority ?? DBNull.Value);
        command.Parameters.AddWithValue("$beforeJson", JsonSerializer.Serialize(patch.Before));
        command.Parameters.AddWithValue("$afterJson", JsonSerializer.Serialize(patch.After));
        command.Parameters.AddWithValue("$analysisStatus", patch.AnalysisStatus.ToString());
        command.Parameters.AddWithValue("$indexedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task PersistUnityAssetAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        Guid modId,
        UnityAsset asset,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModUnityAssetIndex
                (GameId, ModId, SourcePath, AssetPath, AssetType, Size, Sha256,
                 AnalysisStatus, IndexedAt)
            VALUES
                ($gameId, $modId, $sourcePath, $assetPath, $assetType, $size, $sha256,
                 $analysisStatus, $indexedAt)
            ON CONFLICT(GameId, ModId, SourcePath, AssetPath) DO UPDATE SET
                AssetType = excluded.AssetType,
                Size = excluded.Size,
                Sha256 = excluded.Sha256,
                AnalysisStatus = excluded.AnalysisStatus,
                IndexedAt = excluded.IndexedAt;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        command.Parameters.AddWithValue("$sourcePath", asset.SourcePath);
        command.Parameters.AddWithValue("$assetPath", asset.AssetPath);
        command.Parameters.AddWithValue("$assetType", asset.AssetType);
        command.Parameters.AddWithValue("$size", asset.Size);
        command.Parameters.AddWithValue("$sha256", (object?)asset.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$analysisStatus", asset.AnalysisStatus.ToString());
        command.Parameters.AddWithValue("$indexedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task PersistGodotResourceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        Guid modId,
        GodotResource resource,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModGodotResourceIndex
                (GameId, ModId, SourcePath, ResourcePath, ResourceType, Size, Sha256,
                 AnalysisStatus, FormatVersion, IndexedAt)
            VALUES
                ($gameId, $modId, $sourcePath, $resourcePath, $resourceType, $size, $sha256,
                 $analysisStatus, $formatVersion, $indexedAt)
            ON CONFLICT(GameId, ModId, ResourcePath) DO UPDATE SET
                SourcePath = excluded.SourcePath,
                ResourceType = excluded.ResourceType,
                Size = excluded.Size,
                Sha256 = excluded.Sha256,
                AnalysisStatus = excluded.AnalysisStatus,
                FormatVersion = excluded.FormatVersion,
                IndexedAt = excluded.IndexedAt;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        command.Parameters.AddWithValue("$sourcePath", resource.SourcePath);
        command.Parameters.AddWithValue("$resourcePath", resource.ResourcePath);
        command.Parameters.AddWithValue("$resourceType", resource.ResourceType);
        command.Parameters.AddWithValue("$size", resource.Size);
        command.Parameters.AddWithValue("$sha256", (object?)resource.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$analysisStatus", resource.AnalysisStatus.ToString());
        command.Parameters.AddWithValue("$formatVersion", (object?)resource.FormatVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$indexedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task PersistGodotScriptAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        Guid modId,
        GodotScriptInteraction script,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ModGodotScriptIndex
                (GameId, ModId, ScriptPath, FunctionName, InteractionKind, TargetClass,
                 SourcePath, AnalysisStatus, IndexedAt)
            VALUES
                ($gameId, $modId, $scriptPath, $functionName, $interactionKind, $targetClass,
                 $sourcePath, $analysisStatus, $indexedAt)
            ON CONFLICT(GameId, ModId, ScriptPath, FunctionName, InteractionKind) DO UPDATE SET
                TargetClass = excluded.TargetClass,
                SourcePath = excluded.SourcePath,
                AnalysisStatus = excluded.AnalysisStatus,
                IndexedAt = excluded.IndexedAt;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        command.Parameters.AddWithValue("$scriptPath", script.ScriptPath);
        command.Parameters.AddWithValue("$functionName", script.FunctionName);
        command.Parameters.AddWithValue("$interactionKind", script.InteractionKind);
        command.Parameters.AddWithValue("$targetClass", (object?)script.TargetClass ?? DBNull.Value);
        command.Parameters.AddWithValue("$sourcePath", script.SourcePath);
        command.Parameters.AddWithValue("$analysisStatus", script.AnalysisStatus.ToString());
        command.Parameters.AddWithValue("$indexedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DetectGodotResourceConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<(ModRow Mod, GodotResource Resource)> resources,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken)
    {
        foreach (var group in resources
                     .Where(item => item.Resource.ResourcePath.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
                     .GroupBy(item => item.Resource.ResourcePath, StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(item => item.Mod.Id).Distinct().ToArray();
            if (owners.Length < 2)
                continue;

            var ownerEntries = owners
                .Select(owner => group.First(item => item.Mod.Id == owner))
                .ToArray();
            var hashes = ownerEntries
                .Select(item => item.Resource.Sha256)
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var missing = ownerEntries.Any(item =>
                string.IsNullOrWhiteSpace(item.Resource.Sha256));
            var active = ownerEntries.Any(item => IsActive(item.Mod));
            var inactive = ownerEntries.Any(item => !IsActive(item.Mod));

            if (missing)
            {
                await PersistEdgeAsync(
                    connection, transaction, gameId, owners,
                    ModConflictState.Unknown,
                    "Brak pełnej zawartości zasobu do rozstrzygnięcia kolizji.",
                    [group.Key],
                    ModConflictSeverity.Unknown,
                    ModConflictConfidence.Low,
                    "GodotPckOrArchive",
                    ["Zasób ma niedostępną lub niepełną sumę SHA-256."],
                    active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                    ModConflictState.Unknown,
                    cancellationToken);
            }
            else if (hashes.Length > 1)
            {
                await PersistEdgeAsync(
                    connection, transaction, gameId, owners,
                    inactive && active
                        ? ModConflictState.PotentialConflict
                        : ModConflictState.FileConflict,
                    "Różna zawartość zasobów Godot znajduje się pod identyczną ścieżką res://.",
                    [group.Key],
                    active && !inactive ? ModConflictSeverity.Major : ModConflictSeverity.Medium,
                    ModConflictConfidence.High,
                    "GodotPckOrArchive",
                    ownerEntries.Select(item =>
                        $"{item.Mod.Id:D}: {item.Resource.ResourceType}: {item.Resource.Sha256}").ToArray(),
                    active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                    inactive && active
                        ? ModConflictState.PotentialConflict
                        : ModConflictState.FileConflict,
                    cancellationToken);
            }
        }
    }

    private static void ParseUnrealPlugin(
        ModRow mod,
        string sourcePath,
        string resourcePath,
        byte[] bytes,
        ICollection<(ModRow Mod, UnrealResource Resource)> resources)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return;
            var root = document.RootElement;
            var pluginId = root.TryGetProperty("FriendlyName", out var name)
                ? name.GetString()
                : root.TryGetProperty("FileVersion", out var version)
                    ? version.GetRawText()
                    : null;
            if (!string.IsNullOrWhiteSpace(pluginId))
            {
                var engineVersion = root.TryGetProperty("EngineVersion", out var engine)
                    ? engine.GetString() ?? string.Empty
                    : string.Empty;
                resources.Add((mod, new UnrealResource(
                    sourcePath,
                    "plugin://" + pluginId,
                    "Plugin",
                    bytes.Length,
                    Convert.ToHexString(SHA256.HashData(
                        Encoding.UTF8.GetBytes(pluginId + "|" + engineVersion))).ToLowerInvariant(),
                    "uplugin",
                    null,
                    null,
                    ModConflictState.PotentialConflict)));
            }
            if (root.TryGetProperty("CanContainContent", out var content)
                && content.ValueKind == JsonValueKind.True)
            {
                resources.Add((mod, new UnrealResource(
                    sourcePath,
                    "plugin-content://" + resourcePath,
                    "PluginContent",
                    bytes.Length,
                    null,
                    "uplugin",
                    null,
                    null,
                    ModConflictState.PotentialConflict)));
            }
        }
        catch (JsonException) { }
    }

    private static void ParseUnrealIni(
        ModRow mod,
        string sourcePath,
        string resourcePath,
        byte[] bytes,
        ICollection<(ModRow Mod, UnrealResource Resource)> resources)
    {
        try
        {
            var text = Encoding.UTF8.GetString(bytes);
            var sectionName = "Default";
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith(';') || trimmed.StartsWith('#'))
                    continue;
                var section = Regex.Match(trimmed, @"^\[([^\]]+)\]");
                if (section.Success)
                {
                    sectionName = section.Groups[1].Value;
                    continue;
                }
                var equals = trimmed.IndexOf('=');
                if (equals > 0)
                {
                    var key = trimmed[..equals].Trim();
                    var value = trimmed[(equals + 1)..].Trim();
                    if (key.Length is > 0 and < 256)
                    {
                        resources.Add((mod, new UnrealResource(
                            sourcePath,
                            $"ini://{resourcePath}/{sectionName}/{key}",
                            "Config",
                            bytes.Length,
                            Convert.ToHexString(SHA256.HashData(
                                Encoding.UTF8.GetBytes(sectionName + "|" + key + "|" + value))).ToLowerInvariant(),
                            "INI",
                            null,
                            null,
                            ModConflictState.PotentialConflict)));
                    }
                }
            }
        }
        catch (DecoderFallbackException) { }
    }

    private static async Task DetectUnrealAssetConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<(ModRow Mod, UnrealResource Resource)> resources,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken)
    {
        foreach (var group in resources
                     .Where(item => !item.Resource.ResourcePath.StartsWith("io://", StringComparison.OrdinalIgnoreCase))
                     .GroupBy(item => item.Resource.ResourcePath, StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(item => item.Mod.Id).Distinct().ToArray();
            if (owners.Length < 2)
                continue;

            var ownerEntries = owners
                .Select(owner => group.First(item => item.Mod.Id == owner))
                .ToArray();
            var hashes = ownerEntries
                .Select(item => item.Resource.Sha256)
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var missing = ownerEntries.Any(item => string.IsNullOrWhiteSpace(item.Resource.Sha256));
            var active = ownerEntries.Any(item => IsActive(item.Mod));
            var inactive = ownerEntries.Any(item => !IsActive(item.Mod));

            if (missing)
            {
                await PersistEdgeAsync(
                    connection, transaction, gameId, owners,
                    ModConflictState.Unknown,
                    "Brak pełnych danych zasobu Unreal do rozstrzygnięcia kolizji.",
                    [group.Key],
                    ModConflictSeverity.Unknown,
                    ModConflictConfidence.Low,
                    "UnrealPackageOrArchive",
                    ["Zasób lub kontener nie został w pełni zidentyfikowany."],
                    active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                    ModConflictState.Unknown,
                    cancellationToken);
            }
            else if (hashes.Length > 1)
            {
                var resourceType = ownerEntries
                    .Select(item => item.Resource.ResourceType)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .SingleOrDefault() ?? "Unknown";
                var isPlugin = resourceType.Equals("Plugin", StringComparison.OrdinalIgnoreCase);
                var isConfig = resourceType.Equals("Config", StringComparison.OrdinalIgnoreCase);
                await PersistEdgeAsync(
                    connection, transaction, gameId, owners,
                    inactive && active
                        ? ModConflictState.PotentialConflict
                        : isPlugin || isConfig
                            ? ModConflictState.PotentialConflict
                            : ModConflictState.FileConflict,
                    isPlugin
                        ? "Ten sam identyfikator pluginu Unreal ma różne metadane lub wersję silnika."
                        : isConfig
                            ? "Ta sama kluczowa wartość konfiguracji Unreal ma różne deklaracje."
                            : "Różna zawartość zasobów Unreal znajduje się pod identyczną ścieżką montowania.",
                    [group.Key],
                    active && !inactive ? ModConflictSeverity.Major : ModConflictSeverity.Medium,
                    ModConflictConfidence.High,
                    "UnrealPackageOrArchive",
                    ownerEntries.Select(item =>
                        $"{item.Mod.Id:D}: {item.Resource.ResourceType}: {item.Resource.Sha256}").ToArray(),
                    active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                    inactive && active ? ModConflictState.PotentialConflict : ModConflictState.FileConflict,
                    cancellationToken);
            }
        }
    }

    private static async Task DetectUnityAssemblyConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<(ModRow Mod, UnityAssembly Assembly)> assemblies,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken)
    {
        foreach (var group in assemblies.GroupBy(
                     item => item.Assembly.AssemblyName,
                     StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(item => item.Mod.Id).Distinct().ToArray();
            if (owners.Length < 2)
                continue;

            var ownerEntries = owners
                .Select(owner => group.First(item => item.Mod.Id == owner))
                .ToArray();
            var versions = ownerEntries
                .Select(item => item.Assembly.AssemblyVersion)
                .Where(version => !string.IsNullOrWhiteSpace(version))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var shas = ownerEntries
                .Select(item => item.Assembly.Sha256)
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var runtimes = ownerEntries
                .Select(item => item.Assembly.Runtime)
                .Where(runtime => !string.IsNullOrWhiteSpace(runtime))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var loaders = ownerEntries
                .Select(item => item.Assembly.Loader)
                .Where(loader => !string.IsNullOrWhiteSpace(loader))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var unknownMetadata = ownerEntries.Any(item =>
                item.Assembly.AnalysisStatus == ModConflictState.Unknown
                || string.IsNullOrWhiteSpace(item.Assembly.Sha256)
                || string.IsNullOrWhiteSpace(item.Assembly.AssemblyName));

            if (unknownMetadata)
            {
                var activeUnknown = ownerEntries.Any(item => IsActive(item.Mod));
                var inactiveUnknown = ownerEntries.Any(item => !IsActive(item.Mod));
                await PersistEdgeAsync(
                    connection, transaction, gameId, owners,
                    ModConflictState.Unknown,
                    "Powtarzająca się nazwa Assembly nie ma wystarczających metadanych PE.",
                    [group.Key],
                    ModConflictSeverity.Unknown,
                    ModConflictConfidence.Low,
                    "UnityDllMetadata",
                    ["Uszkodzony lub niekompletny DLL; nie ustalono wersji ani metadanych."],
                    activeUnknown && inactiveUnknown
                        ? ModConflictScope.Mixed
                        : inactiveUnknown
                            ? ModConflictScope.Potential
                            : ModConflictScope.Current,
                    ModConflictState.Unknown,
                    cancellationToken);
                continue;
            }

            if (shas.Length <= 1 && versions.Length <= 1 && runtimes.Length <= 1)
                continue;

            var active = ownerEntries.Any(item => IsActive(item.Mod));
            var inactive = ownerEntries.Any(item => !IsActive(item.Mod));
            var hasRuntimeConflict = runtimes.Length > 1;
            var hasLoaderConflict = loaders.Length > 1;
            var state = hasRuntimeConflict || hasLoaderConflict
                ? ModConflictState.PotentialConflict
                : ModConflictState.DeclaredConflict;
            await PersistEdgeAsync(
                connection, transaction, gameId, owners,
                state,
                hasRuntimeConflict
                    ? "Te same Assembly są wskazane dla różnych środowisk Unity."
                    : hasLoaderConflict
                        ? "Te same Assembly są przypisane do różnych loaderów Unity."
                        : "Wiele modów zawiera ten sam identyfikator Assembly w różnych wersjach.",
                [group.Key],
                hasRuntimeConflict || hasLoaderConflict
                    ? ModConflictSeverity.Major
                    : ModConflictSeverity.Medium,
                ModConflictConfidence.Medium,
                "UnityDllMetadata",
                ownerEntries.Select(item =>
                    $"{item.Mod.Id:D}: {item.Assembly.AssemblyName} "
                    + $"{item.Assembly.AssemblyVersion ?? "Unknown"} "
                    + $"runtime={item.Assembly.Runtime ?? "Unknown"} "
                    + $"loader={item.Assembly.Loader ?? "Unknown"}").ToArray(),
                active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                state,
                cancellationToken);
        }
    }

    private static async Task DetectUnityHarmonyConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<(ModRow Mod, UnityHarmonyPatch Patch)> patches,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken)
    {
        foreach (var group in patches
                     .Where(item => !string.IsNullOrWhiteSpace(item.Patch.TargetType)
                         || !string.IsNullOrWhiteSpace(item.Patch.TargetMethod))
                     .GroupBy(item =>
                         $"{item.Patch.TargetType ?? "Unknown"}|{item.Patch.TargetMethod ?? "Unknown"}|{item.Patch.Signature ?? "Unknown"}",
                         StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(item => item.Mod.Id).Distinct().ToArray();
            if (owners.Length < 2)
                continue;
            var active = group.Any(item => IsActive(item.Mod));
            var inactive = group.Any(item => !IsActive(item.Mod));
            var kinds = group.Select(item => item.Patch.PatchKind).Distinct().ToArray();
            await PersistEdgeAsync(
                connection, transaction, gameId, owners,
                ModConflictState.PotentialConflict,
                "Wiele modów statycznie ingeruje w tę samą celową funkcję Harmony.",
                [group.Key.Replace('|', ':')],
                kinds.Contains("HarmonyTranspiler", StringComparer.OrdinalIgnoreCase)
                    ? ModConflictSeverity.Major
                    : ModConflictSeverity.Medium,
                ModConflictConfidence.Medium,
                "UnityHarmonyMetadata",
                kinds.Select(kind => $"Typ patcha: {kind}").ToArray(),
                active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                ModConflictState.PotentialConflict,
                cancellationToken);
        }

        foreach (var group in patches
                     .Where(item => string.IsNullOrWhiteSpace(item.Patch.TargetType)
                         && string.IsNullOrWhiteSpace(item.Patch.TargetMethod))
                     .GroupBy(item => item.Patch.PatchKind, StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(item => item.Mod.Id).Distinct().ToArray();
            if (owners.Length < 2)
                continue;
            await PersistEdgeAsync(
                connection, transaction, gameId, owners,
                ModConflictState.Unknown,
                "Harmony wykryto statycznie, ale celu metody nie udało się jednoznacznie ustalić.",
                [group.Key],
                ModConflictSeverity.Unknown,
                ModConflictConfidence.Low,
                "UnityHarmonyMetadata",
                ["Dynamiczny lub nieparsowalny cel Harmony; brak założenia o konflikcie."],
                ModConflictScope.Current,
                ModConflictState.Unknown,
                cancellationToken);
        }
    }

    private static async Task DetectUnityAssetConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<(ModRow Mod, UnityAsset Asset)> assets,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken)
    {
        foreach (var group in assets
                     .Where(item => !item.Asset.AssetPath.StartsWith("config://", StringComparison.OrdinalIgnoreCase))
                     .GroupBy(item => item.Asset.AssetPath, StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(item => item.Mod.Id).Distinct().ToArray();
            if (owners.Length < 2)
                continue;
            var ownerEntries = owners
                .Select(owner => group.First(item => item.Mod.Id == owner))
                .ToArray();
            var shas = ownerEntries
                .Select(item => item.Asset.Sha256)
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var active = ownerEntries.Any(item => IsActive(item.Mod));
            var inactive = ownerEntries.Any(item => !IsActive(item.Mod));
            if (ownerEntries.Any(item =>
                    item.Asset.AnalysisStatus == ModConflictState.Unknown
                    || string.IsNullOrWhiteSpace(item.Asset.Sha256)))
            {
                await PersistEdgeAsync(
                    connection, transaction, gameId, owners,
                    ModConflictState.Unknown,
                    "Brak pełnej zawartości zasobu Unity do rozstrzygnięcia kolizji.",
                    [group.Key],
                    ModConflictSeverity.Unknown,
                    ModConflictConfidence.Low,
                    "UnityAssetIndex",
                    ["Zasób ma niedostępną lub niepełną sumę SHA-256."],
                    active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                    ModConflictState.Unknown,
                    cancellationToken);
                continue;
            }
            if (shas.Length <= 1)
                continue;
            await PersistEdgeAsync(
                connection, transaction, gameId, owners,
                inactive && active ? ModConflictState.PotentialConflict : ModConflictState.FileConflict,
                "Różne Unity AssetBundle lub zasoby używają tej samej znormalizowanej ścieżki.",
                [group.Key],
                active && !inactive ? ModConflictSeverity.Major : ModConflictSeverity.Medium,
                ModConflictConfidence.High,
                "UnityAssetIndex",
                ownerEntries.Select(item =>
                    $"{item.Mod.Id:D}: {item.Asset.AssetType}: {item.Asset.Sha256}").ToArray(),
                active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                inactive && active ? ModConflictState.PotentialConflict : ModConflictState.FileConflict,
                cancellationToken);
        }

        foreach (var group in assets
                     .Where(item => item.Asset.AssetPath.StartsWith("config://", StringComparison.OrdinalIgnoreCase))
                     .GroupBy(item => item.Asset.AssetPath, StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(item => item.Mod.Id).Distinct().ToArray();
            if (owners.Length < 2)
                continue;
            var shas = group
                .Select(item => item.Asset.Sha256)
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (shas.Length <= 1)
                continue;
            await PersistEdgeAsync(
                connection, transaction, gameId, owners,
                ModConflictState.PotentialConflict,
                "Ta sama sekcja i klucz konfiguracji Unity mają różne wartości.",
                [group.Key],
                ModConflictSeverity.Medium,
                ModConflictConfidence.Medium,
                "UnityConfigIndex",
                ["Różne znormalizowane wartości ustawień."],
                ModConflictScope.Mixed,
                ModConflictState.PotentialConflict,
                cancellationToken);
        }
    }

    private static bool IsUnityAssetExtension(string extension) =>
        extension.Equals(".assets", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".bundle", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".assetbundle", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".fbx", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".mat", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".shader", StringComparison.OrdinalIgnoreCase);

    private static string GetUnityAssetType(string extension) => extension.ToLowerInvariant() switch
    {
        ".assets" or ".bundle" or ".assetbundle" => "AssetBundle",
        ".png" or ".jpg" or ".jpeg" or ".tga" => "Texture",
        ".fbx" or ".obj" => "Model",
        ".mat" => "Material",
        ".wav" or ".ogg" or ".mp3" => "Audio",
        ".shader" => "Shader",
        ".cfg" or ".ini" or ".json" => "Config",
        _ => "Unknown"
    };

    private static string NormalizeUnityAssetPath(string relative) =>
        "unity://" + relative.Replace('\\', '/').TrimStart('/');

    private static bool IsUnityFrameworkAssemblyPath(string path)
    {
        var segments = path.Replace('\\', '/').Split('/');
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (segments[index].Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
                && segments[index + 1].Equals("core", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsUnityPackageMetadataPath(string path)
    {
        var fileName = path.Replace('\\', '/').Split('/').LastOrDefault();
        return fileName is not null
            && (fileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("icon.png", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task DetectGodotScriptConflictsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<(ModRow Mod, GodotScriptInteraction Script)> scripts,
        IReadOnlyCollection<ModRow> mods,
        CancellationToken cancellationToken)
    {
        foreach (var group in scripts
                     .GroupBy(item =>
                         $"{item.Script.ScriptPath}|{item.Script.FunctionName}|{item.Script.TargetClass ?? string.Empty}",
                         StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.Select(item => item.Mod.Id).Distinct().ToArray();
            if (owners.Length < 2)
                continue;

            var interactions = group
                .Select(item => item.Script.InteractionKind)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var declared = group.Any(item =>
                item.Script.AnalysisStatus == ModConflictState.DeclaredConflict);
            var active = group.Any(item => IsActive(item.Mod));
            var inactive = group.Any(item => !IsActive(item.Mod));
            if (interactions.All(kind =>
                    kind.Equals("Extension", StringComparison.OrdinalIgnoreCase)
                    || kind.Equals("Hook", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            await PersistEdgeAsync(
                connection, transaction, gameId, owners,
                declared
                    ? ModConflictState.DeclaredConflict
                    : ModConflictState.PotentialConflict,
                declared
                    ? "Manifest Godot deklaruje niekompatybilność z innym modem."
                    : "Wiele modów statycznie ingeruje w tę samą ścieżkę skryptu lub funkcję.",
                [group.Key.Replace('|', ':')],
                ModConflictSeverity.Medium,
                ModConflictConfidence.Medium,
                "GodotScriptAnalysis",
                interactions.Select(kind => $"Typ ingerencji: {kind}").ToArray(),
                active && inactive ? ModConflictScope.Mixed : inactive ? ModConflictScope.Potential : ModConflictScope.Current,
                declared
                    ? ModConflictState.DeclaredConflict
                    : ModConflictState.PotentialConflict,
                cancellationToken);
        }
    }

    private static Guid? ResolveDeclarationTarget(
        IReadOnlyCollection<ModRow> mods,
        ModDependencyDeclaration declaration)
    {
        if (!string.IsNullOrWhiteSpace(declaration.TargetModId)
            && Guid.TryParse(declaration.TargetModId, out var targetId))
        {
            return mods.Any(mod => mod.Id == targetId) ? targetId : null;
        }

        var candidates = mods.Where(mod =>
        {
            var identity = mod.Identity;
            if (identity is null)
                return false;

            var identifiers = new[]
            {
                identity.OriginalId,
                identity.Name,
                identity.OriginalId,
                declaration.TargetPackageId
            };
            var pluginIdentifiers = identity.Plugins.SelectMany(plugin => new[]
            {
                plugin.OriginalId,
                plugin.Name,
                plugin.AssemblyName
            });
            return identifiers.Concat(pluginIdentifiers).Any(identifier =>
                !string.IsNullOrWhiteSpace(identifier)
                && (string.Equals(identifier, declaration.TargetModId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(identifier, declaration.TargetPackageId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(identifier, declaration.TargetName, StringComparison.OrdinalIgnoreCase)));
        }).Select(mod => mod.Id).Distinct().ToArray();

        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static async Task PersistEdgeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid gameId,
        IReadOnlyCollection<Guid> modIds,
        ModConflictState state,
        string reason,
        IReadOnlyCollection<string> problemPaths,
        ModConflictSeverity severity,
        ModConflictConfidence confidence,
        string source,
        IReadOnlyCollection<string> evidence,
        ModConflictScope scope,
        ModConflictState status,
        CancellationToken cancellationToken)
    {
        var uniqueModIds = modIds.Distinct().OrderBy(id => id).ToArray();
        if (uniqueModIds.Length < 2)
            return;

        var signatureParts = new[]
        {
            gameId.ToString("D"),
            string.Join(",", uniqueModIds.Select(id => id.ToString("D"))),
            state.ToString(),
            reason,
            string.Join("|", problemPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)),
            string.Join("|", evidence)
        };
        var edgeId = CreateDeterministicGuid(string.Join(";", signatureParts));

        await using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO ModConflictEdges
                    (Id, GameId, State, Reason, ProblemPathsJson, Severity, Confidence,
                     Source, EvidenceJson, Scope, Status, VerifiedAt)
                VALUES
                    ($id, $gameId, $state, $reason, $problemPaths, $severity, $confidence,
                     $source, $evidence, $scope, $status, $verifiedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    State = excluded.State,
                    Reason = excluded.Reason,
                    ProblemPathsJson = excluded.ProblemPathsJson,
                    Severity = excluded.Severity,
                    Confidence = excluded.Confidence,
                    Source = excluded.Source,
                    EvidenceJson = excluded.EvidenceJson,
                    Scope = excluded.Scope,
                    Status = excluded.Status,
                    VerifiedAt = excluded.VerifiedAt;
                """;
            upsert.Parameters.AddWithValue("$id", edgeId.ToString("D"));
            upsert.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
            upsert.Parameters.AddWithValue("$state", state.ToString());
            upsert.Parameters.AddWithValue("$reason", reason);
            upsert.Parameters.AddWithValue("$problemPaths", JsonSerializer.Serialize(problemPaths));
            upsert.Parameters.AddWithValue("$severity", severity.ToString());
            upsert.Parameters.AddWithValue("$confidence", confidence.ToString());
            upsert.Parameters.AddWithValue("$source", source);
            upsert.Parameters.AddWithValue("$evidence", JsonSerializer.Serialize(evidence));
            upsert.Parameters.AddWithValue("$scope", scope.ToString());
            upsert.Parameters.AddWithValue("$status", status.ToString());
            upsert.Parameters.AddWithValue("$verifiedAt", DateTimeOffset.UtcNow.ToString("O"));
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var modId in uniqueModIds)
        {
            await using var member = connection.CreateCommand();
            member.Transaction = transaction;
            member.CommandText = """
                INSERT OR IGNORE INTO ModConflictMembers (EdgeId, ModId)
                VALUES ($edgeId, $modId);
                """;
            member.Parameters.AddWithValue("$edgeId", edgeId.ToString("D"));
            member.Parameters.AddWithValue("$modId", modId.ToString("D"));
            await member.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static Guid CreateDeterministicGuid(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        return new Guid(bytes);
    }

    internal static async Task<byte[]> ReadBoundedBytesAsync(
        Stream stream,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var requested = (int)Math.Min(buffer.Length, maximumBytes - output.Length + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, requested), cancellationToken);
            if (read == 0)
                return output.ToArray();
            if (output.Length + read > maximumBytes)
                throw new InvalidDataException("Przekroczono limit indeksowanego pliku.");
            output.Write(buffer, 0, read);
        }
    }

    private static async Task<string> CalculateSha256Async(
        Stream stream,
        CancellationToken cancellationToken,
        long? maximumBytes = null)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (maximumBytes.HasValue && total > maximumBytes.Value)
                throw new InvalidDataException("Przekroczono limit indeksowanego pliku.");
            sha.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool IsSha256(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length == 64
        && value.All(Uri.IsHexDigit);

    private static bool IsActive(ModRow mod) =>
        mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnrealResourceExtension(string extension) =>
        extension.Equals(".uasset", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".uexp", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".ubulk", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".umap", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".ushaderbytecode", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".uplugin", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".ini", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".fbx", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".obj", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".usf", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".ushader", StringComparison.OrdinalIgnoreCase);

    private static string GetUnrealResourceType(string extension) => extension.ToLowerInvariant() switch
    {
        ".umap" => "Map",
        ".uasset" => "Asset",
        ".uexp" or ".ubulk" => "AssetPayload",
        ".png" or ".jpg" or ".jpeg" or ".tga" or ".exr" => "Texture",
        ".fbx" or ".obj" => "Model",
        ".wav" or ".ogg" or ".mp3" => "Audio",
        ".usf" or ".ushader" or ".ushaderbytecode" => "Shader",
        ".ini" => "Config",
        ".uplugin" => "Plugin",
        _ => "Unknown"
    };

    private static string NormalizeUnrealResourcePath(string relative)
    {
        var path = relative.Replace('\\', '/').TrimStart('/');
        if (!path.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith("/Engine/", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith("/Script/", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith("/Plugins/", StringComparison.OrdinalIgnoreCase))
        {
            path = "/Game/" + path;
        }
        return path;
    }

    private static string NormalizeMountedUnrealPath(string? mountPoint, string path)
    {
        var mounted = path.Replace('\\', '/');
        if (!mounted.StartsWith("/", StringComparison.Ordinal))
            mounted = "/" + mounted;
        if (!string.IsNullOrWhiteSpace(mountPoint)
            && mounted.StartsWith(mountPoint, StringComparison.OrdinalIgnoreCase))
            return mounted;
        if (!string.IsNullOrWhiteSpace(mountPoint))
            return mountPoint.TrimEnd('/') + "/" + mounted.TrimStart('/');
        return mounted;
    }

    private static string? ReadUnrealMountPoint(byte[] index)
    {
        foreach (var candidate in new[] { 0, 4, 8, 16, 32, 64 })
        {
            if (candidate + 4 > index.Length)
                continue;
            var length = BitConverter.ToInt32(index, candidate);
            if (length is > 0 and < 4096
                && candidate + 4 + length <= index.Length)
            {
                var text = Encoding.UTF8.GetString(index, candidate + 4, length);
                text = text.TrimEnd('\0');
                if (text.StartsWith("../../", StringComparison.Ordinal)
                    || text.StartsWith("/", StringComparison.Ordinal)
                    || text.Contains("..\\", StringComparison.Ordinal)
                    || text.Contains("/Game/", StringComparison.OrdinalIgnoreCase))
                    return text;
            }
        }
        return null;
    }

    private static List<string> ExtractUnrealResourcePaths(byte[] data)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = Encoding.UTF8.GetString(data);
        foreach (Match match in Regex.Matches(
                     text,
                     @"(?:\.\./|/)(?:Game|Engine|Script|Plugins)/[A-Za-z0-9_.\-/\\]+",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            var path = match.Value.Replace('\\', '/');
            if (path.IndexOf('\0') >= 0)
                continue;
            if (IsUnrealResourceExtension(Path.GetExtension(path)))
                paths.Add(path);
        }
        foreach (Match match in Regex.Matches(
                     text,
                     @"[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-/\\]+\.(?:uasset|uexp|ubulk|umap)",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            paths.Add(match.Value.Replace('\\', '/'));
        }
        return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string NormalizeSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return string.Empty;
        try
        {
            return Path.GetFullPath(source.Replace('/', '\\'));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return source.Replace('/', '\\').Trim();
        }
    }

    private static bool IsPathWithinRoot(string root, string destination)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            var fullDestination = Path.GetFullPath(destination);
            var relative = Path.GetRelativePath(fullRoot, fullDestination);
            return relative != ".."
                && !relative.StartsWith(
                    ".." + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal)
                && !Path.IsPathRooted(relative);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string NormalizeDestination(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination))
            return string.Empty;
        try
        {
            return Path.GetFullPath(destination.Replace('/', '\\'));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return destination.Replace('/', '\\').Trim().TrimStart('\\');
        }
    }
}
