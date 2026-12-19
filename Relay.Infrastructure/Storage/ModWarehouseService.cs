using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class ModWarehouseService(AppDataPaths paths) : IModWarehouseService
{
    private static readonly ConcurrentDictionary<string, (long Length, long Ticks, string Sha256)> ShaCache = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private const int MaximumShaCacheEntries = 512;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private const string ArchiveManifestFileName = ".relay-archive-manifest.json";
    private const string ArchiveRecoveryDirectoryName = ".relay-archive-recovery";

    private sealed class ArchiveManifest
    {
        public Guid GameId { get; set; }
        public Guid ModId { get; set; }
        public List<ArchiveRecord> Archives { get; set; } = [];
    }

    private sealed class ArchiveRecord
    {
        public required string FileName { get; set; }
        public required string Sha256 { get; set; }
        public required long Size { get; set; }
    }

    public string ModsDirectory => paths.ModsDirectory;

    public string EnsureGameFolder(Game game)
    {
        paths.EnsureDirectories();
        var existing = FindManifestFolder(paths.ModsDirectory, "GameId", game.Id);
        if (existing is not null)
        {
            WriteGameManifest(existing, game);
            return existing;
        }

        var folderName = $"{Sanitize(game.Name)}-{game.Id.ToString("N")[..8]}";
        var folder = Path.Combine(paths.ModsDirectory, folderName);
        CreateOwnedDirectory(folder);
        WriteGameManifest(folder, game, createNew: true);
        return folder;
    }

    public string EnsureModFolder(Game game, Mod mod)
    {
        var gameFolder = EnsureGameFolder(game);
        var existing = FindManifestFolder(gameFolder, "ModId", mod.Id);
        if (existing is not null)
        {
            WriteModManifest(existing, game, mod);
            return existing;
        }

        var folderName = $"{Sanitize(mod.Name)}-{mod.Id.ToString("N")[..8]}";
        var folder = Path.Combine(gameFolder, folderName);
        CreateOwnedDirectory(folder);
        WriteModManifest(folder, game, mod, createNew: true);
        return folder;
    }

    private static string EnsureModFolder(
        Game game,
        Mod mod,
        string gameFolder,
        Dictionary<Guid, string> folderIndex)
    {
        if (folderIndex.TryGetValue(mod.Id, out var existing) && Directory.Exists(existing))
        {
            WriteModManifest(existing, game, mod);
            return existing;
        }

        var folderName = $"{Sanitize(mod.Name)}-{mod.Id.ToString("N")[..8]}";
        var folder = Path.Combine(gameFolder, folderName);
        CreateOwnedDirectory(folder);
        WriteModManifest(folder, game, mod, createNew: true);
        folderIndex[mod.Id] = folder;
        return folder;
    }

    public Task<string> StoreArchiveAsync(
        Game game,
        Mod mod,
        string sourceArchivePath,
        CancellationToken cancellationToken = default) =>
        StoreArchiveAsync(game, mod, sourceArchivePath, null, cancellationToken);

    private async Task<string> StoreArchiveAsync(
        Game game,
        Mod mod,
        string sourceArchivePath,
        string? resolvedModFolder,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceArchivePath);
        if (!File.Exists(sourceArchivePath))
            throw new FileNotFoundException("Nie znaleziono archiwum moda.", sourceArchivePath);

        var sourceInfo = new FileInfo(sourceArchivePath);
        var sourceHash = await CalculateSha256Async(sourceArchivePath, cancellationToken);
        if (mod.Identity is not null
            && !string.IsNullOrWhiteSpace(mod.ArchivePath)
            && string.Equals(
                Path.GetFullPath(sourceArchivePath),
                Path.GetFullPath(mod.ArchivePath),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal)
            && ModIdentityAnalyzer.IsArchiveCurrent(mod.Identity, mod)
            && !sourceHash.Equals(mod.Identity.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(
                $"Archiwum moda nie odpowiada aktualnemu fingerprintowi SHA-256; nie utworzono kopii odzyskiwania: {sourceArchivePath}");
        }
        await EnsureRecoveryCopyAsync(sourceArchivePath, sourceHash, sourceInfo.Length, cancellationToken);
        var modFolder = resolvedModFolder ?? EnsureModFolder(game, mod);
        var sourceName = Path.GetFileName(sourceArchivePath);
        var destination = Path.Combine(modFolder, sourceName);
        if (File.Exists(destination))
        {
            if (!await FilesEqualAsync(sourceArchivePath, destination, cancellationToken))
            {
                destination = Path.Combine(modFolder,
                    $"{Path.GetFileNameWithoutExtension(sourceName)}-{mod.Id.ToString("N")[..8]}{Path.GetExtension(sourceName)}");
            }
        }

        if (!File.Exists(destination))
            await CopyVerifiedAsync(sourceArchivePath, destination, sourceHash, sourceInfo.Length, cancellationToken);
        else
            await VerifyFileAsync(destination, sourceHash, sourceInfo.Length, cancellationToken);

        await RecordArchiveAsync(
            modFolder,
            game.Id,
            mod.Id,
            Path.GetFileName(destination),
            sourceHash,
            sourceInfo.Length,
            cancellationToken);
        return destination;
    }

    public async Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyArchivesAsync(
        Game game,
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<BackgroundVerificationIssue>();
        var gameFolder = FindManifestFolder(paths.ModsDirectory, "GameId", game.Id);
        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(mod.ArchivePath))
                continue;

            var modFolder = gameFolder is null
                ? null
                : FindManifestFolder(gameFolder, "ModId", mod.Id);
            if (modFolder is null)
            {
                issues.Add(CreateArchiveIssue(
                    game,
                    mod,
                    "ModArchiveManifestMissing",
                    mod.ArchivePath,
                    "Nie znaleziono katalogu ani manifestu archiwum moda w STORAGE."));
                continue;
            }

            var archivePath = Path.GetFullPath(mod.ArchivePath);
            if (!IsWithinDirectory(modFolder, archivePath))
            {
                issues.Add(CreateArchiveIssue(
                    game,
                    mod,
                    "ModArchiveOutsideStorage",
                    archivePath,
                    "Ścieżka archiwum moda znajduje się poza jego trwałym katalogiem STORAGE."));
                continue;
            }

            var manifestPath = Path.Combine(modFolder, ArchiveManifestFileName);
            ArchiveManifest manifest;
            try
            {
                manifest = await ReadArchiveManifestAsync(manifestPath, game.Id, mod.Id, cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                issues.Add(CreateArchiveIssue(
                    game,
                    mod,
                    "ModArchiveManifestInvalid",
                    manifestPath,
                    $"Nie można zweryfikować manifestu STORAGE: {exception.Message}"));
                continue;
            }

            var record = manifest.Archives.FirstOrDefault(item =>
                item.FileName.Equals(Path.GetFileName(archivePath), StringComparison.OrdinalIgnoreCase));
            if (record is null || !IsSha256(record.Sha256))
            {
                issues.Add(CreateArchiveIssue(
                    game,
                    mod,
                    "ModArchiveManifestEntryMissing",
                    archivePath,
                    "Manifest STORAGE nie zawiera prawidłowej sumy kontrolnej archiwum moda."));
                continue;
            }

            try
            {
                ModLibraryService.EnsureNoReparsePoints(paths.ModsDirectory, archivePath);
                await VerifyFileAsync(archivePath, record.Sha256, record.Size, cancellationToken);
            }
            catch (FileNotFoundException)
            {
                issues.Add(CreateArchiveIssue(
                    game,
                    mod,
                    "ModArchiveFileMissing",
                    archivePath,
                    "Brakuje archiwum moda zapisanego w STORAGE."));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                issues.Add(CreateArchiveIssue(
                    game,
                    mod,
                    "ModArchiveFileChanged",
                    archivePath,
                    $"Archiwum moda nie przeszło kontroli SHA-256: {exception.Message}"));
            }

            var recoveryPath = GetRecoveryCopyPath(record.Sha256);
            try
            {
                ModLibraryService.EnsureNoReparsePoints(paths.ModsDirectory, recoveryPath);
                await VerifyFileAsync(recoveryPath, record.Sha256, record.Size, cancellationToken);
            }
            catch (FileNotFoundException)
            {
                issues.Add(CreateArchiveIssue(
                    game,
                    mod,
                    "ModArchiveRecoveryCopyMissing",
                    recoveryPath,
                    "Brakuje niezależnej kopii odzyskiwania archiwum moda."));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                issues.Add(CreateArchiveIssue(
                    game,
                    mod,
                    "ModArchiveRecoveryCopyChanged",
                    recoveryPath,
                    $"Kopia odzyskiwania archiwum moda nie przeszła kontroli SHA-256: {exception.Message}"));
            }
        }

        return issues;
    }

    public async Task RestoreArchiveAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mod);
        if (mod.GameId != game.Id || string.IsNullOrWhiteSpace(mod.ArchivePath))
            throw new InvalidOperationException("Nie można powiązać archiwum moda z wybraną grą.");

        var gameFolder = FindManifestFolder(paths.ModsDirectory, "GameId", game.Id)
            ?? throw new DirectoryNotFoundException("Nie znaleziono trwałego katalogu STORAGE tej gry.");
        var modFolder = FindManifestFolder(gameFolder, "ModId", mod.Id)
            ?? throw new DirectoryNotFoundException("Nie znaleziono trwałego katalogu STORAGE tego moda.");
        var archivePath = Path.GetFullPath(mod.ArchivePath);
        if (!IsWithinDirectory(modFolder, archivePath))
            throw new IOException("Ścieżka archiwum moda znajduje się poza jego katalogiem STORAGE.");

        var manifest = await ReadArchiveManifestAsync(
            Path.Combine(modFolder, ArchiveManifestFileName),
            game.Id,
            mod.Id,
            cancellationToken);
        var record = manifest.Archives.FirstOrDefault(item =>
            item.FileName.Equals(Path.GetFileName(archivePath), StringComparison.OrdinalIgnoreCase));
        if (record is null || !IsSha256(record.Sha256))
            throw new InvalidDataException("Manifest STORAGE nie zawiera sumy kontrolnej archiwum do odzyskania.");

        var recoveryPath = GetRecoveryCopyPath(record.Sha256);
        ModLibraryService.EnsureNoReparsePoints(paths.ModsDirectory, archivePath);
        ModLibraryService.EnsureNoReparsePoints(paths.ModsDirectory, recoveryPath);
        await VerifyFileAsync(recoveryPath, record.Sha256, record.Size, cancellationToken);
        if (File.Exists(archivePath))
        {
            var archiveInfo = new FileInfo(archivePath);
            if (archiveInfo.Length == record.Size)
            {
                await using var archiveStream = File.OpenRead(archivePath);
                var archiveHash = Convert.ToHexString(
                    await SHA256.HashDataAsync(archiveStream, cancellationToken)).ToLowerInvariant();
                if (archiveHash.Equals(record.Sha256, StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }

        var temporaryPath = Path.Combine(
            modFolder,
            $".{Path.GetFileName(archivePath)}.{Guid.NewGuid():N}.restore");
        try
        {
            await CopyVerifiedAsync(
                recoveryPath,
                temporaryPath,
                record.Sha256,
                record.Size,
                cancellationToken);
            File.Move(temporaryPath, archivePath, overwrite: true);
            await VerifyFileAsync(archivePath, record.Sha256, record.Size, cancellationToken);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    public async Task<bool> VerifyRecoveryCopyAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mod);
        if (mod.GameId != game.Id || string.IsNullOrWhiteSpace(mod.ArchivePath))
            return false;

        var gameFolder = FindManifestFolder(paths.ModsDirectory, "GameId", game.Id);
        if (gameFolder is null)
            return false;
        var modFolder = FindManifestFolder(gameFolder, "ModId", mod.Id);
        if (modFolder is null)
            return false;

        var manifest = await ReadArchiveManifestAsync(
            Path.Combine(modFolder, ArchiveManifestFileName),
            game.Id,
            mod.Id,
            cancellationToken);
        var archivePath = Path.GetFullPath(mod.ArchivePath);
        var record = manifest.Archives.FirstOrDefault(item =>
            item.FileName.Equals(Path.GetFileName(archivePath), StringComparison.OrdinalIgnoreCase));
        if (record is null || !IsSha256(record.Sha256))
            return false;

        try
        {
            await VerifyFileAsync(
                GetRecoveryCopyPath(record.Sha256),
                record.Sha256,
                record.Size,
                cancellationToken);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or JsonException)
        {
            return false;
        }
    }

    public async Task RemoveArchiveAsync(
        Game game,
        Mod mod,
        string archivePath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        if (!IsSha256(expectedSha256))
            throw new InvalidDataException("Nie podano prawidłowej sumy SHA-256 archiwum do usunięcia.");

        var gameFolder = FindManifestFolder(paths.ModsDirectory, "GameId", game.Id)
            ?? throw new DirectoryNotFoundException("Nie znaleziono katalogu gry w STORAGE.");
        var modFolder = FindManifestFolder(gameFolder, "ModId", mod.Id)
            ?? throw new DirectoryNotFoundException("Nie znaleziono katalogu moda w STORAGE.");
        var fullArchivePath = Path.GetFullPath(archivePath);
        if (!IsWithinDirectory(modFolder, fullArchivePath))
            throw new InvalidDataException("Archiwum do usunięcia znajduje się poza katalogiem moda w STORAGE.");
        if (!string.IsNullOrWhiteSpace(mod.ArchivePath)
            && string.Equals(
                fullArchivePath,
                Path.GetFullPath(mod.ArchivePath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Nie można usunąć archiwum wskazanego przez bieżący rekord moda.");
        }

        var manifestPath = Path.Combine(modFolder, ArchiveManifestFileName);
        var manifest = await ReadArchiveManifestAsync(manifestPath, game.Id, mod.Id, cancellationToken);
        var archiveName = Path.GetFileName(fullArchivePath);
        var record = manifest.Archives.FirstOrDefault(item =>
            item.FileName.Equals(archiveName, StringComparison.OrdinalIgnoreCase));
        if (record is null
            || !record.Sha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Manifest STORAGE nie potwierdza dokładnego archiwum i jego sumy SHA-256.");
        }

        ModLibraryService.EnsureNoReparsePoints(paths.ModsDirectory, fullArchivePath);
        await VerifyFileAsync(fullArchivePath, record.Sha256, record.Size, cancellationToken);

        var originalArchives = manifest.Archives.ToArray();
        manifest.Archives.Remove(record);
        await WriteArchiveManifestAsync(manifestPath, manifest, cancellationToken);
        try
        {
            File.Delete(fullArchivePath);
        }
        catch
        {
            manifest.Archives = originalArchives.ToList();
            await WriteArchiveManifestAsync(manifestPath, manifest, CancellationToken.None);
            throw;
        }

        PruneUnreferencedRecoveryCopies();
    }

    public void DeleteMod(Game game, Mod mod)
    {
        var gameFolder = EnsureGameFolder(game);
        var modFolder = FindManifestFolder(gameFolder, "ModId", mod.Id);
        if (modFolder is not null)
            Directory.Delete(modFolder, recursive: true);
        PruneUnreferencedRecoveryCopies();
    }

    public ModWarehouseDeletion? StageDeleteMod(Game game, Mod mod)
    {
        var gameFolder = EnsureGameFolder(game);
        var modFolder = FindManifestFolder(gameFolder, "ModId", mod.Id);
        if (modFolder is null)
            return null;

        var stagedFolder = Path.Combine(gameFolder, $".relay-delete-{Guid.NewGuid():N}");
        Directory.Move(modFolder, stagedFolder);
        return new ModWarehouseDeletion(modFolder, stagedFolder);
    }

    public void RestoreStagedModDeletion(ModWarehouseDeletion deletion)
    {
        ValidateDeletionPaths(deletion);
        if (!Directory.Exists(deletion.StagedPath))
            throw new DirectoryNotFoundException($"Nie znaleziono archiwum oczekującego na przywrócenie: {deletion.StagedPath}");
        if (Directory.Exists(deletion.OriginalPath))
            throw new IOException($"Nie można przywrócić archiwum; folder docelowy już istnieje: {deletion.OriginalPath}");
        Directory.Move(deletion.StagedPath, deletion.OriginalPath);
    }

    public ModWarehouseCommitResult CommitStagedModDeletion(ModWarehouseDeletion deletion)
    {
        ValidateDeletionPaths(deletion);
        PruneUnreferencedRecoveryCopies();
        if (Directory.Exists(deletion.StagedPath))
        {
            try
            {
                Directory.Delete(deletion.StagedPath, recursive: true);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return new ModWarehouseCommitResult(
                    $"Usunięcie moda zostało zatwierdzone, ale pozostały pliki oczekujące na sprzątanie: {exception.Message}");
            }
        }

        return new ModWarehouseCommitResult(null);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> MigrateAsync(
        IReadOnlyCollection<Game> games,
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken = default)
    {
        var migrated = new Dictionary<Guid, string>();
        var gamesById = games
            .GroupBy(game => game.Id)
            .ToDictionary(group => group.Key, group => group.First());
        var modsToMigrate = mods
            .Where(mod => gamesById.ContainsKey(mod.GameId)
                && !string.IsNullOrWhiteSpace(mod.ArchivePath)
                && File.Exists(mod.ArchivePath))
            .ToArray();
        var modsByGameId = modsToMigrate
            .GroupBy(mod => mod.GameId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var gameFolders = new Dictionary<Guid, string>();
        var modFolderIndexes = new Dictionary<Guid, Dictionary<Guid, string>>();
        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var gameFolder = EnsureGameFolder(game);
            if (!gameFolders.ContainsKey(game.Id))
            {
                gameFolders.Add(game.Id, gameFolder);
                if (modsByGameId.ContainsKey(game.Id))
                    modFolderIndexes.Add(game.Id, FindManifestFolders(gameFolder, "ModId"));
            }
        }

        foreach (var mod in modsToMigrate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var game = gamesById[mod.GameId];

            var modFolder = EnsureModFolder(
                game,
                mod,
                gameFolders[game.Id],
                modFolderIndexes[game.Id]);
            if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
                continue;

            try
            {
                var storedPath = await StoreArchiveAsync(
                    game,
                    mod,
                    mod.ArchivePath,
                    modFolder,
                    cancellationToken);
                if (!string.Equals(storedPath, mod.ArchivePath, StringComparison.OrdinalIgnoreCase))
                    migrated[mod.Id] = storedPath;
            }
            catch (IOException)
            {
                // Keep both the database record and the original archive; migration remains retryable.
            }
            catch (UnauthorizedAccessException)
            {
                // Keep both the database record and the original archive; migration remains retryable.
            }
        }

        return migrated;
    }

    private static string? FindManifestFolder(string parent, string idProperty, Guid id)
        => FindManifestFolders(parent, idProperty).GetValueOrDefault(id);

    private static Dictionary<Guid, string> FindManifestFolders(string parent, string idProperty)
    {
        var folders = new Dictionary<Guid, string>();
        if (!Directory.Exists(parent))
            return folders;
        foreach (var directory in Directory.EnumerateDirectories(parent))
        {
            if (Path.GetFileName(directory).StartsWith(".relay-delete-", StringComparison.OrdinalIgnoreCase))
                continue;
            var manifest = Path.Combine(directory, ".relay-manifest.json");
            if (!File.Exists(manifest))
                continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                if (document.RootElement.TryGetProperty(idProperty, out var value)
                    && Guid.TryParse(value.GetString(), out var found))
                {
                    if (!folders.TryAdd(found, directory))
                        throw new InvalidDataException(
                            $"Znaleziono więcej niż jeden katalog STORAGE dla {idProperty} {found:D}.");
                }
            }
            catch (IOException) { }
            catch (JsonException) { }
        }
        return folders;
    }

    private static void CreateOwnedDirectory(string folder)
    {
        if (Directory.Exists(folder))
            throw new IOException($"Nie można potwierdzić właściciela istniejącego katalogu STORAGE: {folder}");
        Directory.CreateDirectory(folder);
    }

    private static void WriteManifest(string folder, string contents, bool createNew)
    {
        var path = Path.Combine(folder, ".relay-manifest.json");
        if (!createNew)
        {
            File.WriteAllText(path, contents);
            return;
        }

        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write(contents);
    }

    private static void WriteGameManifest(string folder, Game game, bool createNew = false)
    {
        WriteManifest(folder, JsonSerializer.Serialize(new
            {
                GameId = game.Id,
                GameName = game.Name,
                InstallPath = game.InstallPath
            }, JsonOptions), createNew);
    }

    private static void WriteModManifest(string folder, Game game, Mod mod, bool createNew = false)
    {
        WriteManifest(folder, JsonSerializer.Serialize(new
            {
                GameId = game.Id,
                ModId = mod.Id,
                ModName = mod.Name,
                Status = mod.Status,
                Format = mod.Format,
                ModType = mod.ModType
            }, JsonOptions), createNew);
    }

    private static async Task<bool> FilesEqualAsync(
        string left,
        string right,
        CancellationToken cancellationToken)
    {
        var leftInfo = new FileInfo(left);
        var rightInfo = new FileInfo(right);
        if (leftInfo.Length != rightInfo.Length)
            return false;
        var leftHash = await CalculateSha256Async(left, cancellationToken);
        var rightHash = await CalculateSha256Async(right, cancellationToken);
        return leftHash.Equals(rightHash, StringComparison.OrdinalIgnoreCase);
    }

    private async Task EnsureRecoveryCopyAsync(
        string sourcePath,
        string sha256,
        long size,
        CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        var directory = Path.Combine(paths.ModsDirectory, ArchiveRecoveryDirectoryName);
        Directory.CreateDirectory(directory);
        var destination = GetRecoveryCopyPath(sha256);
        if (File.Exists(destination))
        {
            await VerifyFileAsync(destination, sha256, size, cancellationToken);
            return;
        }

        var temporaryPath = Path.Combine(directory, $".{sha256}.{Guid.NewGuid():N}.tmp");
        try
        {
            await CopyVerifiedAsync(sourcePath, temporaryPath, sha256, size, cancellationToken);
            try
            {
                File.Move(temporaryPath, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                await VerifyFileAsync(destination, sha256, size, cancellationToken);
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private async Task RecordArchiveAsync(
        string modFolder,
        Guid gameId,
        Guid modId,
        string fileName,
        string sha256,
        long size,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(modFolder, ArchiveManifestFileName);
        ArchiveManifest manifest;
        if (File.Exists(manifestPath))
        {
            manifest = await ReadArchiveManifestAsync(manifestPath, gameId, modId, cancellationToken);
        }
        else
        {
            manifest = new ArchiveManifest { GameId = gameId, ModId = modId };
        }

        var existing = manifest.Archives.FirstOrDefault(item =>
            item.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && !existing.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Manifest STORAGE już przypisuje inną zawartość do archiwum: {fileName}");
        if (existing is null)
        {
            manifest.Archives.Add(new ArchiveRecord
            {
                FileName = fileName,
                Sha256 = sha256,
                Size = size
            });
        }
        await WriteArchiveManifestAsync(manifestPath, manifest, cancellationToken);
    }

    private static async Task<ArchiveManifest> ReadArchiveManifestAsync(
        string manifestPath,
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken)
    {
        ModLibraryService.EnsureNoReparsePoints(
            Path.GetDirectoryName(manifestPath)!,
            manifestPath);
        await using var stream = new FileStream(
            manifestPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var manifest = await JsonSerializer.DeserializeAsync<ArchiveManifest>(
            stream,
            JsonOptions,
            cancellationToken)
            ?? throw new InvalidDataException("Manifest archiwum jest pusty.");
        if (manifest.GameId != gameId || manifest.ModId != modId)
            throw new InvalidDataException("Manifest archiwum należy do innej gry lub moda.");
        return manifest;
    }

    private static async Task WriteArchiveManifestAsync(
        string manifestPath,
        ArchiveManifest manifest,
        CancellationToken cancellationToken)
    {
        var temporaryPath = manifestPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             4096,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, manifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private async Task CopyVerifiedAsync(
        string sourcePath,
        string destinationPath,
        string expectedSha256,
        long expectedSize,
        CancellationToken cancellationToken)
    {
        using var directoryLease = ModLibraryService.PinFileParent(destinationPath, createDirectories: true);
        ModLibraryService.EnsureNoReparsePoints(paths.ModsDirectory, destinationPath);
        using var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var source = new FileStream(
                         sourcePath,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.Read,
                         64 * 1024,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var destination = new FileStream(
                         destinationPath,
                         FileMode.CreateNew,
                         FileAccess.Write,
                         FileShare.None,
                         64 * 1024,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                sourceHash.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            await destination.FlushAsync(cancellationToken);
            destination.Flush(flushToDisk: true);
        }

        var actualHash = Convert.ToHexString(sourceHash.GetHashAndReset()).ToLowerInvariant();
        if (!actualHash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)
            || new FileInfo(destinationPath).Length != expectedSize)
        {
            throw new IOException($"Kopia archiwum nie przeszła weryfikacji SHA-256: {destinationPath}");
        }
    }

    private static async Task VerifyFileAsync(
        string filePath,
        string expectedSha256,
        long expectedSize,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Nie znaleziono pliku archiwum.", filePath);
        var info = new FileInfo(filePath);
        await using var stream = File.OpenRead(filePath);
        var actualHash = Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        if (info.Length != expectedSize
            || !actualHash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"SHA-256 lub rozmiar pliku nie odpowiada manifestowi: {filePath}");
        }
    }

    private string GetRecoveryCopyPath(string sha256) =>
        Path.Combine(paths.ModsDirectory, ArchiveRecoveryDirectoryName, $"{sha256.ToLowerInvariant()}.archive");

    private static bool IsWithinDirectory(string directory, string path)
    {
        var fullDirectory = Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullDirectory, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal);
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static BackgroundVerificationIssue CreateArchiveIssue(
        Game game,
        Mod mod,
        string code,
        string path,
        string description) =>
        new()
        {
            GameId = game.Id,
            GameName = game.Name,
            ModId = mod.Id,
            ModName = mod.Name,
            Code = code,
            Path = path,
            Description = description
        };

    private static async Task<string> CalculateSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        if (ShaCache.TryGetValue(fullPath, out var cached)
            && cached.Length == info.Length
            && cached.Ticks == info.LastWriteTimeUtc.Ticks)
        {
            return cached.Sha256;
        }
        await using var stream = File.OpenRead(path);
        var sha256 = Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        if (ShaCache.Count >= MaximumShaCacheEntries)
        {
            var oldestKey = ShaCache.Keys.FirstOrDefault();
            if (oldestKey is not null)
                ShaCache.TryRemove(oldestKey, out _);
        }
        ShaCache[fullPath] = (info.Length, info.LastWriteTimeUtc.Ticks, sha256);
        return sha256;
    }

    private void PruneUnreferencedRecoveryCopies()
    {
        var recoveryDirectory = Path.Combine(paths.ModsDirectory, ArchiveRecoveryDirectoryName);
        if (!Directory.Exists(recoveryDirectory))
            return;

        foreach (var gameDirectory in Directory.EnumerateDirectories(paths.ModsDirectory))
        {
            if (string.Equals(gameDirectory, recoveryDirectory, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
                continue;
            if (!File.Exists(Path.Combine(gameDirectory, ".relay-manifest.json")))
                return;
            foreach (var modDirectory in Directory.EnumerateDirectories(gameDirectory))
            {
                if (!File.Exists(Path.Combine(modDirectory, ".relay-manifest.json"))
                    || !File.Exists(Path.Combine(modDirectory, ArchiveManifestFileName)))
                    return;
            }
        }

        var referencedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifestPath in Directory.EnumerateFiles(
                     paths.ModsDirectory,
                     ArchiveManifestFileName,
                     SearchOption.AllDirectories))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<ArchiveManifest>(
                    File.ReadAllText(manifestPath),
                    JsonOptions);
                if (manifest is null || manifest.Archives is null)
                    return;
                foreach (var archive in manifest.Archives)
                {
                    if (!IsSha256(archive.Sha256))
                        return;
                    referencedHashes.Add(archive.Sha256);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
                return;
            }
        }

        foreach (var recoveryPath in Directory.EnumerateFiles(recoveryDirectory, "*.archive"))
        {
            if (referencedHashes.Contains(Path.GetFileNameWithoutExtension(recoveryPath)))
                continue;
            File.Delete(recoveryPath);
        }
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
            builder.Append(invalid.Contains(character) || character is '/' or '\\' ? '_' : character);
        var result = builder.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(result) ? "Relay" : result;
    }

    private void ValidateDeletionPaths(ModWarehouseDeletion deletion)
    {
        ArgumentNullException.ThrowIfNull(deletion);
        var root = Path.GetFullPath(paths.ModsDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var original = Path.GetFullPath(deletion.OriginalPath);
        var staged = Path.GetFullPath(deletion.StagedPath);
        if (!original.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            || !staged.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                Path.GetDirectoryName(original),
                Path.GetDirectoryName(staged),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Ścieżki archiwum muszą wskazywać ten sam folder wewnątrz magazynu Relay.", nameof(deletion));
        }
    }
}
