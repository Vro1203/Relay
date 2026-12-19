using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class GameBackupService(
    AppDataPaths paths,
    IOperationLogger? logger = null) : IGameBackupService
{
    private const string ManifestFileName = ".relay-backup-manifest.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gameLocks = new();
    private readonly ConcurrentDictionary<Guid, string> _gameFolders = new();

    public async Task EnsureGameFolderAsync(
        Game game,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        var gameLock = _gameLocks.GetOrAdd(game.Id, _ => new SemaphoreSlim(1, 1));
        await gameLock.WaitAsync(cancellationToken);
        try
        {
            await EnsureGameFolderCoreAsync(game, cancellationToken);
        }
        finally
        {
            gameLock.Release();
        }
    }

    public async Task<string> BackupOriginalFileAsync(
        Game game,
        string originalPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);
        var gameLock = _gameLocks.GetOrAdd(game.Id, _ => new SemaphoreSlim(1, 1));
        await gameLock.WaitAsync(cancellationToken);
        try
        {
            var gameFolder = await EnsureGameFolderCoreAsync(game, cancellationToken);
            var fullGamePath = Path.GetFullPath(game.InstallPath);
            var fullOriginalPath = Path.GetFullPath(originalPath);
            var relativePath = Path.GetRelativePath(fullGamePath, fullOriginalPath);
            if (Path.IsPathRooted(relativePath)
                || relativePath.Equals(".", PathComparison)
                || relativePath.Equals("..", PathComparison)
                || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison)
                || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, PathComparison))
            {
                throw new IOException("Nie można wykonać kopii pliku spoza katalogu gry.");
            }

            if (!File.Exists(fullOriginalPath))
                throw new FileNotFoundException("Nie znaleziono oryginalnego pliku gry do kopii.", fullOriginalPath);

            var backupPath = Path.GetFullPath(Path.Combine(gameFolder, relativePath));
            using var sourceLease = ModLibraryService.PinFileParent(fullOriginalPath);
            using var backupLease = ModLibraryService.PinFileParent(backupPath, createDirectories: true);
            ModLibraryService.EnsureNoReparsePoints(fullGamePath, fullOriginalPath);
            ModLibraryService.EnsureNoReparsePoints(gameFolder, backupPath);

            var manifest = await ReadManifestAsync(gameFolder, game.Id, cancellationToken);
            if (!string.IsNullOrWhiteSpace(manifest.InstallPath)
                && !SameDirectoryPath(manifest.InstallPath, fullGamePath))
            {
                throw new IOException(
                    "Katalog kopii jest powiązany z inną lokalizacją gry; Relay nie użyje ani nie zmieni tych kopii.");
            }

            var manifestPath = Path.Combine(gameFolder, ManifestFileName);
            var manifestKey = NormalizeManifestPath(relativePath);
            if (manifest.Files.TryGetValue(manifestKey, out var existingRecord))
            {
                await VerifyBackupFileAsync(backupPath, existingRecord, cancellationToken);
                return backupPath;
            }

            GameBackupRecord copiedHash;
            if (File.Exists(backupPath))
            {
                copiedHash = await VerifyUnregisteredBackupAsync(
                    fullOriginalPath,
                    backupPath,
                    cancellationToken);
            }
            else
            {
                copiedHash = await CopyAndHashAsync(fullOriginalPath, backupPath, cancellationToken);
            }
            manifest.Files[manifestKey] = copiedHash;
            await WriteManifestAsync(manifestPath, manifest, cancellationToken);
            return backupPath;
        }
        finally
        {
            gameLock.Release();
        }
    }

    public async Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyAsync(
        Game game,
        IReadOnlyCollection<string> requiredOriginalPaths,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<BackgroundVerificationIssue>();
        var gameFolder = await FindGameFolderForVerificationAsync(game, cancellationToken);
        if (gameFolder is null)
        {
            issues.Add(CreateIssue(
                game,
                "BackupFolderMissing",
                paths.BackupsDirectory,
                "Nie znaleziono trwałego katalogu kopii tej gry."));
            return issues;
        }

        GameBackupManifest manifest;
        try
        {
            manifest = await ReadManifestAsync(gameFolder, game.Id, cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            issues.Add(CreateIssue(
                game,
                "BackupManifestInvalid",
                Path.Combine(gameFolder, ManifestFileName),
                $"Nie można odczytać manifestu kopii: {exception.Message}"));
            return issues;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(manifest.InstallPath)
                && !SameDirectoryPath(manifest.InstallPath, game.InstallPath))
            {
                issues.Add(CreateIssue(
                    game,
                    "BackupInstallPathChanged",
                    gameFolder,
                    "Katalog kopii należy do innej lokalizacji gry; kopie nie zostały uznane za aktualne."));
                return issues;
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            issues.Add(CreateIssue(
                game,
                "BackupManifestInvalid",
                Path.Combine(gameFolder, ManifestFileName),
                $"Manifest kopii zawiera nieprawidłową ścieżkę instalacji: {exception.Message}"));
            return issues;
        }

        var requiredRelativePaths = new HashSet<string>(PathComparer());
        foreach (var originalPath in requiredOriginalPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetRelativeGamePath(game.InstallPath, originalPath, out var relativePath))
            {
                issues.Add(CreateIssue(
                    game,
                    "RequiredBackupOutsideGame",
                    originalPath,
                    "Rejestr wskazuje wymagany backup poza katalogiem gry."));
                continue;
            }

            var manifestKey = NormalizeManifestPath(relativePath);
            requiredRelativePaths.Add(manifestKey);
            if (!manifest.Files.ContainsKey(manifestKey))
            {
                issues.Add(CreateIssue(
                    game,
                    "RequiredBackupMissing",
                    originalPath,
                    "Plik został wcześniej nadpisany, ale brak jego oryginalnego backupu."));
            }
        }

        foreach (var (relativePath, record) in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSafeRelativePath(relativePath))
            {
                issues.Add(CreateIssue(
                    game,
                    "BackupManifestInvalidPath",
                    relativePath,
                    "Manifest zawiera ścieżkę backupu poza katalogiem gry."));
                continue;
            }

            var backupPath = Path.GetFullPath(Path.Combine(gameFolder, relativePath));
            try
            {
                ModLibraryService.EnsureNoReparsePoints(gameFolder, backupPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                issues.Add(CreateIssue(
                    game,
                    "BackupManifestInvalidPath",
                    relativePath,
                    exception.Message));
                continue;
            }

            if (!File.Exists(backupPath))
            {
                issues.Add(CreateIssue(
                    game,
                    requiredRelativePaths.Contains(NormalizeManifestPath(relativePath))
                        ? "RequiredBackupMissing"
                        : "BackupFileMissing",
                    backupPath,
                    "Brakuje pliku backupu zapisanego w manifeście."));
                continue;
            }

            var info = new FileInfo(backupPath);
            if (info.Length != record.Size)
            {
                issues.Add(CreateIssue(
                    game,
                    "BackupFileChanged",
                    backupPath,
                    "Rozmiar pliku backupu nie odpowiada zapisanej kopii."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(record.Sha256))
            {
                issues.Add(CreateIssue(
                    game,
                    "BackupHashMissing",
                    backupPath,
                    "Manifest nie zawiera SHA-256 wymaganej kopii."));
                continue;
            }

            bool isValid;
            try
            {
                await using var stream = File.OpenRead(backupPath);
                var actualHash = Convert.ToHexString(
                    await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
                isValid = actualHash.Equals(record.Sha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                issues.Add(CreateIssue(
                    game,
                    "BackupFileUnreadable",
                    backupPath,
                    $"Nie można odczytać pliku backupu: {exception.Message}"));
                continue;
            }

            if (!isValid)
            {
                issues.Add(CreateIssue(
                    game,
                    "BackupHashMismatch",
                    backupPath,
                    "SHA-256 pliku backupu nie odpowiada zapisanej kopii."));
            }
        }

        return issues;
    }

    private async Task<string> EnsureGameFolderCoreAsync(
        Game game,
        CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        if (_gameFolders.TryGetValue(game.Id, out var cachedFolder))
        {
            await AddInstallPathToLegacyManifestAsync(cachedFolder, game, cancellationToken);
            return cachedFolder;
        }

        foreach (var candidate in Directory.EnumerateDirectories(paths.BackupsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestPath = Path.Combine(candidate, ManifestFileName);
            if (!File.Exists(manifestPath))
                continue;

            var manifest = await ReadManifestAsync(candidate, null, cancellationToken);
            if (manifest.GameId == game.Id)
            {
                await AddInstallPathToLegacyManifestAsync(candidate, game, cancellationToken);
                _gameFolders[game.Id] = candidate;
                return candidate;
            }
        }

        var baseName = SanitizeFolderName(game.Name);
        var folder = Path.Combine(paths.BackupsDirectory, baseName);
        if (Directory.Exists(folder))
            folder = Path.Combine(paths.BackupsDirectory, $"{baseName}-{game.Id.ToString("N")[..8]}");
        if (Directory.Exists(folder))
            folder = Path.Combine(paths.BackupsDirectory, $"{baseName}-{game.Id:N}");
        if (Directory.Exists(folder))
            throw new IOException($"Nie można bezpiecznie utworzyć katalogu kopii dla gry „{game.Name}”.");

        Directory.CreateDirectory(folder);
        var newManifest = new GameBackupManifest
        {
            GameId = game.Id,
            GameName = game.Name,
            InstallPath = Path.GetFullPath(game.InstallPath)
        };
        await WriteManifestAsync(
            Path.Combine(folder, ManifestFileName),
            newManifest,
            cancellationToken);
        _gameFolders[game.Id] = folder;
        return folder;
    }

    private async Task AddInstallPathToLegacyManifestAsync(
        string gameFolder,
        Game game,
        CancellationToken cancellationToken)
    {
        var manifest = await ReadManifestAsync(gameFolder, game.Id, cancellationToken);
        if (!string.IsNullOrWhiteSpace(manifest.InstallPath))
            return;

        manifest.InstallPath = Path.GetFullPath(game.InstallPath);
        await WriteManifestAsync(
            Path.Combine(gameFolder, ManifestFileName),
            manifest,
            cancellationToken);
    }

    public async Task<GameBackupFile?> GetVerifiedOriginalBackupAsync(
        Guid gameId,
        string originalPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);
        var gameLock = _gameLocks.GetOrAdd(gameId, _ => new SemaphoreSlim(1, 1));
        await gameLock.WaitAsync(cancellationToken);
        try
        {
            var gameFolder = await FindGameFolderByIdAsync(gameId, cancellationToken);
            if (gameFolder is null)
                return null;

            var manifest = await ReadManifestAsync(gameFolder, gameId, cancellationToken);
            if (string.IsNullOrWhiteSpace(manifest.InstallPath)
                || !TryGetRelativeGamePath(manifest.InstallPath, originalPath, out var relativePath)
                || !manifest.Files.TryGetValue(NormalizeManifestPath(relativePath), out var record))
            {
                return null;
            }

            var backupPath = Path.GetFullPath(Path.Combine(gameFolder, relativePath));
            ModLibraryService.EnsureNoReparsePoints(gameFolder, backupPath);
            await VerifyBackupFileAsync(backupPath, record, cancellationToken);
            return new GameBackupFile
            {
                Path = backupPath,
                Sha256 = record.Sha256,
                Size = record.Size
            };
        }
        finally
        {
            gameLock.Release();
        }
    }

    private async Task<string?> FindGameFolderByIdAsync(
        Guid gameId,
        CancellationToken cancellationToken)
    {
        if (_gameFolders.TryGetValue(gameId, out var cachedFolder) && Directory.Exists(cachedFolder))
            return cachedFolder;
        if (!Directory.Exists(paths.BackupsDirectory))
            return null;

        foreach (var candidate in Directory.EnumerateDirectories(paths.BackupsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestPath = Path.Combine(candidate, ManifestFileName);
            if (!File.Exists(manifestPath))
                continue;
            try
            {
                var manifest = await ReadManifestAsync(candidate, null, cancellationToken);
                if (manifest.GameId != gameId)
                    continue;
                _gameFolders[gameId] = candidate;
                return candidate;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        return null;
    }

    private static async Task<GameBackupManifest> ReadManifestAsync(
        string gameFolder,
        Guid? expectedGameId,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(gameFolder, ManifestFileName);
        ModLibraryService.EnsureNoReparsePoints(gameFolder, manifestPath);
        await using var stream = new FileStream(
            manifestPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var manifest = await JsonSerializer.DeserializeAsync<GameBackupManifest>(
            stream,
            JsonOptions,
            cancellationToken);
        if (manifest is null || manifest.GameId == Guid.Empty)
            throw new InvalidDataException($"Nieprawidłowy manifest kopii gry: {manifestPath}");
        if (expectedGameId is not null && manifest.GameId != expectedGameId)
            throw new InvalidDataException($"Manifest kopii należy do innej gry: {manifestPath}");

        manifest.Files = new Dictionary<string, GameBackupRecord>(
            manifest.Files ?? [],
            PathComparer());
        return manifest;
    }

    private static async Task<GameBackupRecord> VerifyUnregisteredBackupAsync(
        string sourcePath,
        string backupPath,
        CancellationToken cancellationToken)
    {
        await using var source = File.OpenRead(sourcePath);
        await using var backup = File.OpenRead(backupPath);
        var sourceHash = Convert.ToHexString(
            await SHA256.HashDataAsync(source, cancellationToken)).ToLowerInvariant();
        var backupHash = Convert.ToHexString(
            await SHA256.HashDataAsync(backup, cancellationToken)).ToLowerInvariant();
        var sourceSize = new FileInfo(sourcePath).Length;
        var backupSize = new FileInfo(backupPath).Length;
        if (sourceSize != backupSize
            || !sourceHash.Equals(backupHash, StringComparison.Ordinal))
        {
            throw new IOException(
                $"Istnieje kopia niezgodna z plikiem źródłowym; Relay nie nadpisze jej: {backupPath}");
        }

        return new GameBackupRecord
        {
            Sha256 = backupHash,
            Size = backupSize,
            LastWriteTimeUtcTicks = new FileInfo(backupPath).LastWriteTimeUtc.Ticks,
            BackedUpAt = DateTimeOffset.UtcNow
        };
    }

    private async Task<GameBackupRecord> CopyAndHashAsync(
        string sourcePath,
        string backupPath,
        CancellationToken cancellationToken)
    {
        if (File.Exists(backupPath))
        {
            throw new IOException(
                $"Istnieje kopia bez manifestu. Relay nie nadpisze jej: {backupPath}");
        }

        var temporaryPath = Path.Combine(
            Path.GetDirectoryName(backupPath)!,
            $".{Path.GetFileName(backupPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = new FileStream(
                             sourcePath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.Read,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(
                             temporaryPath,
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

            var sourceSha256 = Convert.ToHexString(sourceHash.GetHashAndReset()).ToLowerInvariant();
            string copiedSha256;
            await using (var copiedFile = File.OpenRead(temporaryPath))
            {
                copiedSha256 = Convert.ToHexString(
                    await SHA256.HashDataAsync(copiedFile, cancellationToken)).ToLowerInvariant();
            }
            if (!sourceSha256.Equals(copiedSha256, StringComparison.Ordinal))
                throw new IOException($"Weryfikacja SHA-256 kopii nie powiodła się: {backupPath}");

            File.Move(temporaryPath, backupPath, overwrite: false);
            return new GameBackupRecord
            {
                Sha256 = copiedSha256,
                Size = new FileInfo(backupPath).Length,
                LastWriteTimeUtcTicks = new FileInfo(backupPath).LastWriteTimeUtc.Ticks,
                BackedUpAt = DateTimeOffset.UtcNow
            };
        }
        finally
        {
            await TemporaryPathCleanup.DeleteFileAsync(temporaryPath, "game-backup", logger);
        }
    }

    private static async Task VerifyBackupFileAsync(
        string backupPath,
        GameBackupRecord expected,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(backupPath))
            throw new FileNotFoundException("Brakuje zapisanej kopii oryginalnego pliku gry.", backupPath);

        var fileInfo = new FileInfo(backupPath);
        await using var stream = File.OpenRead(backupPath);
        var actualHash = Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        if (fileInfo.Length != expected.Size
            || !actualHash.Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"Kopia oryginalnego pliku jest uszkodzona: {backupPath}");
        }
    }

    private async Task WriteManifestAsync(
        string manifestPath,
        GameBackupManifest manifest,
        CancellationToken cancellationToken)
    {
        using var directoryLease = ModLibraryService.PinFileParent(manifestPath);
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
            await TemporaryPathCleanup.DeleteFileAsync(temporaryPath, "game-backup manifest", logger);
        }
    }

    private static void EnsurePathIsWithin(string rootPath, string candidatePath)
    {
        var root = Path.GetFullPath(rootPath);
        var candidate = Path.GetFullPath(candidatePath);
        var rootPrefix = Path.EndsInDirectorySeparator(root)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootPrefix, PathComparison))
            throw new IOException("Ścieżka kopii wykracza poza katalog Backups gry.");
    }

    private static string NormalizeManifestPath(string path) =>
        path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    private async Task<string?> FindGameFolderForVerificationAsync(
        Game game,
        CancellationToken cancellationToken)
    {
        if (_gameFolders.TryGetValue(game.Id, out var cachedFolder))
            return cachedFolder;
        if (!Directory.Exists(paths.BackupsDirectory))
            return null;

        foreach (var candidate in Directory.EnumerateDirectories(paths.BackupsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestPath = Path.Combine(candidate, ManifestFileName);
            if (!File.Exists(manifestPath))
                continue;
            try
            {
                var manifest = await ReadManifestAsync(candidate, null, cancellationToken);
                if (manifest.GameId == game.Id)
                {
                    _gameFolders[game.Id] = candidate;
                    return candidate;
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
                if (Path.GetFileName(candidate).Equals(
                        SanitizeFolderName(game.Name),
                        PathComparison))
                {
                    _gameFolders[game.Id] = candidate;
                    return candidate;
                }
            }
        }

        var expectedFolder = Path.Combine(paths.BackupsDirectory, SanitizeFolderName(game.Name));
        if (Directory.Exists(expectedFolder))
        {
            _gameFolders[game.Id] = expectedFolder;
            return expectedFolder;
        }

        return null;
    }

    private static bool TryGetRelativeGamePath(
        string gamePath,
        string originalPath,
        out string relativePath)
    {
        var root = Path.GetFullPath(gamePath);
        var original = Path.GetFullPath(originalPath);
        relativePath = Path.GetRelativePath(root, original);
        return IsSafeRelativePath(relativePath);
    }

    private static bool SameDirectoryPath(string firstPath, string secondPath) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(firstPath)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(secondPath)),
            PathComparison);

    private static bool IsSafeRelativePath(string relativePath) =>
        !Path.IsPathRooted(relativePath)
        && !relativePath.Equals(".", PathComparison)
        && !relativePath.Equals("..", PathComparison)
        && !relativePath.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison)
        && !relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, PathComparison);

    private static BackgroundVerificationIssue CreateIssue(
        Game game,
        string code,
        string path,
        string description) =>
        new()
        {
            GameId = game.Id,
            GameName = game.Name,
            Code = code,
            Path = path,
            Description = description
        };

    private static string SanitizeFolderName(string name)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var sanitized = new string(name.Trim()
            .Select(character => invalidCharacters.Contains(character) ? '_' : character)
            .ToArray())
            .TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(sanitized) ? "Game" : sanitized;
    }

    private static StringComparer PathComparer() =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class GameBackupManifest
    {
        public Guid GameId { get; set; }
        public string GameName { get; set; } = string.Empty;
        public string? InstallPath { get; set; }
        public Dictionary<string, GameBackupRecord> Files { get; set; } =
            new(PathComparer());
    }

    private sealed class GameBackupRecord
    {
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
        public long LastWriteTimeUtcTicks { get; set; }
        public DateTimeOffset BackedUpAt { get; set; }
    }

}
