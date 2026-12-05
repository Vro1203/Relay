using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class ModWarehouseService(AppDataPaths paths) : IModWarehouseService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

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
        Directory.CreateDirectory(folder);
        WriteGameManifest(folder, game);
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
        Directory.CreateDirectory(folder);
        WriteModManifest(folder, game, mod);
        return folder;
    }

    public async Task<string> StoreArchiveAsync(
        Game game,
        Mod mod,
        string sourceArchivePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceArchivePath);
        if (!File.Exists(sourceArchivePath))
            throw new FileNotFoundException("Nie znaleziono archiwum moda.", sourceArchivePath);

        var modFolder = EnsureModFolder(game, mod);
        var sourceName = Path.GetFileName(sourceArchivePath);
        var destination = Path.Combine(modFolder, sourceName);
        if (File.Exists(destination))
        {
            if (await FilesEqualAsync(sourceArchivePath, destination, cancellationToken))
                return destination;

            destination = Path.Combine(modFolder,
                $"{Path.GetFileNameWithoutExtension(sourceName)}-{mod.Id.ToString("N")[..8]}{Path.GetExtension(sourceName)}");
        }

        await Task.Run(() => File.Copy(sourceArchivePath, destination, overwrite: false), cancellationToken);
        return destination;
    }

    public void DeleteMod(Game game, Mod mod)
    {
        var gameFolder = EnsureGameFolder(game);
        var modFolder = FindManifestFolder(gameFolder, "ModId", mod.Id);
        if (modFolder is not null)
            Directory.Delete(modFolder, recursive: true);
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

    public void CommitStagedModDeletion(ModWarehouseDeletion deletion)
    {
        ValidateDeletionPaths(deletion);
        if (Directory.Exists(deletion.StagedPath))
            Directory.Delete(deletion.StagedPath, recursive: true);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> MigrateAsync(
        IReadOnlyCollection<Game> games,
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken = default)
    {
        var migrated = new Dictionary<Guid, string>();
        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureGameFolder(game);
        }

        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var game = games.FirstOrDefault(item => item.Id == mod.GameId);
            if (game is null)
                continue;

            var modFolder = EnsureModFolder(game, mod);
            if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
                continue;

            try
            {
                var storedPath = await StoreArchiveAsync(game, mod, mod.ArchivePath, cancellationToken);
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
    {
        if (!Directory.Exists(parent))
            return null;
        foreach (var directory in Directory.EnumerateDirectories(parent))
        {
            var manifest = Path.Combine(directory, ".relay-manifest.json");
            if (!File.Exists(manifest))
                continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                if (document.RootElement.TryGetProperty(idProperty, out var value)
                    && Guid.TryParse(value.GetString(), out var found)
                    && found == id)
                    return directory;
            }
            catch (IOException) { }
            catch (JsonException) { }
        }
        return null;
    }

    private static void WriteGameManifest(string folder, Game game)
    {
        File.WriteAllText(Path.Combine(folder, ".relay-manifest.json"),
            JsonSerializer.Serialize(new
            {
                GameId = game.Id,
                GameName = game.Name,
                InstallPath = game.InstallPath
            }, JsonOptions));
    }

    private static void WriteModManifest(string folder, Game game, Mod mod)
    {
        File.WriteAllText(Path.Combine(folder, ".relay-manifest.json"),
            JsonSerializer.Serialize(new
            {
                GameId = game.Id,
                ModId = mod.Id,
                ModName = mod.Name,
                Status = mod.Status,
                Format = mod.Format,
                ModType = mod.ModType
            }, JsonOptions));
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
        await using var leftStream = File.OpenRead(left);
        await using var rightStream = File.OpenRead(right);
        var buffer = new byte[64 * 1024];
        using var leftHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var rightHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int read;
        while ((read = await leftStream.ReadAsync(buffer, cancellationToken)) > 0)
            leftHash.AppendData(buffer.AsSpan(0, read));
        while ((read = await rightStream.ReadAsync(buffer, cancellationToken)) > 0)
            rightHash.AppendData(buffer.AsSpan(0, read));
        return leftHash.GetHashAndReset().SequenceEqual(rightHash.GetHashAndReset());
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
