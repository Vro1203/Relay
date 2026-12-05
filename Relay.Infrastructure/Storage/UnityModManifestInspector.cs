using System.Text.Json;
using Relay.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;

namespace Relay.Infrastructure.Storage;

internal sealed record UnityModManifest(
    string? Loader,
    bool HasConflictingLoaders,
    string? Game,
    string? Runtime,
    bool HasConflictingRuntimes,
    string? TargetPath,
    string? MetadataError);

internal static class UnityModManifestInspector
{
    private const int MaximumManifestSize = 256 * 1024;
    private const int MaximumManifestCount = 32;

    private static readonly HashSet<string> ManifestNames = new(
        ["manifest.json", "mod.json", "info.json", "plugin.json"],
        StringComparer.OrdinalIgnoreCase);

    public static UnityModManifest Inspect(string root)
    {
        var loaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runtimes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? metadataError = null;

        if (!Directory.Exists(root))
            return Unknown;

        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories)
                     .Where(path => ManifestNames.Contains(Path.GetFileName(path)))
                     .Take(MaximumManifestCount))
        {
            try
            {
                if (new FileInfo(path).Length > MaximumManifestSize)
                {
                    metadataError ??= $"Manifest {Path.GetFileName(path)} przekracza limit rozmiaru.";
                    continue;
                }

                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    continue;

                ReadLoaderValues(document.RootElement, loaders);
                AddStringValues(document.RootElement, games,
                    "game", "gameId", "game_id", "gameName", "game_name",
                    "targetGame", "target_game", "supportedGame", "supported_game");
                ReadRuntimeValues(document.RootElement, runtimes);
                AddStringValues(document.RootElement, targetPaths,
                    "installPath", "install_path", "targetPath", "target_path",
                    "installDirectory", "install_directory");
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
                metadataError ??= $"Nie można odczytać manifestu {Path.GetFileName(path)}: {exception.Message}";
                continue;
            }
        }

        if (loaders.Count > 1)
            metadataError = JoinMetadataErrors(metadataError, "Manifesty wskazują różne Mod Loadery.");
        if (runtimes.Count > 1)
            metadataError = JoinMetadataErrors(metadataError, "Manifesty wskazują różne Unity runtime'y.");

        var validTargetPaths = targetPaths
            .Select(NormalizeTargetPath)
            .Where(path => path is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new UnityModManifest(
            loaders.Count == 1 ? loaders.Single() : null,
            loaders.Count > 1,
            games.Count == 1 ? games.Single() : null,
            runtimes.Count == 1 ? runtimes.Single() : null,
            runtimes.Count > 1,
            validTargetPaths.Length == 1 ? validTargetPaths[0] : null,
            metadataError);
    }

    private static string JoinMetadataErrors(string? current, string next) =>
        string.IsNullOrWhiteSpace(current) ? next : $"{current}{Environment.NewLine}{next}";

    public static bool ArchiveDeclaresLoader(string archivePath)
    {
        using IArchive archive = Path.GetExtension(archivePath).ToLowerInvariant() switch
        {
            ".rar" => RarArchive.OpenArchive(archivePath),
            ".7z" => SevenZipArchive.OpenArchive(archivePath),
            _ => ZipArchive.OpenArchive(archivePath)
        };
        var loaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries
                     .Where(entry => !entry.IsDirectory
                         && entry.Key is not null
                         && entry.Size is > 0 and <= MaximumManifestSize
                         && ManifestNames.Contains(Path.GetFileName(entry.Key.Replace('\\', '/'))))
                     .Take(MaximumManifestCount))
        {
            using var source = entry.OpenEntryStream();
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            var exceededLimit = false;
            int read;
            while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > MaximumManifestSize)
                {
                    exceededLimit = true;
                    break;
                }
                buffer.Write(chunk, 0, read);
            }

            if (exceededLimit || buffer.Length == 0)
                continue;
            buffer.Position = 0;
            try
            {
                using var document = JsonDocument.Parse(buffer);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    ReadLoaderValues(document.RootElement, loaders);
            }
            catch (JsonException)
            {
                continue;
            }

            if (loaders.Count > 1)
                return false;
        }

        return loaders.Count == 1;
    }

    public static bool IsTargetGame(string target, Game game)
    {
        if (target.Equals(game.Id.ToString(), StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(game.SourceAppId)
                && target.Equals(game.SourceAppId, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(game.ProfileId)
                && target.Equals(game.ProfileId, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        static string Normalize(string value) =>
            new(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

        return Normalize(target).Equals(Normalize(game.Name), StringComparison.Ordinal);
    }

    private static void ReadLoaderValues(JsonElement root, HashSet<string> loaders)
    {
        AddLoaderValue(root, loaders, "loader", "modLoader", "mod_loader", "requiredLoader",
            "required_loader");

        if (!TryGetProperty(root, "dependencies", out var dependencies))
            return;

        if (dependencies.ValueKind == JsonValueKind.Array)
        {
            foreach (var dependency in dependencies.EnumerateArray())
            {
                if (dependency.ValueKind == JsonValueKind.String)
                    AddLoaderToken(dependency.GetString(), loaders);
            }
        }
        else if (dependencies.ValueKind == JsonValueKind.Object)
        {
            foreach (var dependency in dependencies.EnumerateObject())
                AddLoaderToken(dependency.Name, loaders);
        }
    }

    private static void AddLoaderValue(JsonElement root, HashSet<string> loaders, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetProperty(root, name, out var value) && value.ValueKind == JsonValueKind.String)
                AddLoaderToken(value.GetString(), loaders);
        }
    }

    private static void AddLoaderToken(string? value, HashSet<string> loaders)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        var tokens = value.Split(
            ['-', '_', ' ', '/', '\\', '.', ':'],
            StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Any(token => token.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
                || token.Equals("BepInExPack", StringComparison.OrdinalIgnoreCase)))
            loaders.Add("BepInEx");
        if (tokens.Any(token => token.Equals("MelonLoader", StringComparison.OrdinalIgnoreCase)))
            loaders.Add("MelonLoader");
    }

    private static void ReadRuntimeValues(JsonElement root, HashSet<string> runtimes)
    {
        foreach (var name in new[] { "runtime", "unityRuntime", "unity_runtime", "scriptingBackend", "scripting_backend" })
        {
            if (!TryGetProperty(root, name, out var value) || value.ValueKind != JsonValueKind.String)
                continue;

            var text = value.GetString();
            if (string.Equals(text, "Mono", StringComparison.OrdinalIgnoreCase))
                runtimes.Add("Mono");
            else if (string.Equals(text, "IL2CPP", StringComparison.OrdinalIgnoreCase))
                runtimes.Add("IL2CPP");
        }
    }

    private static void AddStringValues(JsonElement root, HashSet<string> values, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(root, name, out var value) || value.ValueKind != JsonValueKind.String)
                continue;

            var text = value.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
                values.Add(text);
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? NormalizeTargetPath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim().Trim('/');
        if (normalized.Length == 0
            || Path.IsPathRooted(path)
            || normalized.Split('/').Any(segment => segment is "." or ".."))
        {
            return null;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return null;

        var isBepInExPath = segments.Length >= 2
            && segments[0].Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
            && (segments[1].Equals("plugins", StringComparison.OrdinalIgnoreCase)
                || segments[1].Equals("patchers", StringComparison.OrdinalIgnoreCase)
                || segments[1].Equals("config", StringComparison.OrdinalIgnoreCase));
        var isMelonLoaderPath = segments[0].Equals("Mods", StringComparison.OrdinalIgnoreCase)
            || segments[0].Equals("Plugins", StringComparison.OrdinalIgnoreCase)
            || segments[0].Equals("UserLibs", StringComparison.OrdinalIgnoreCase);
        return isBepInExPath || isMelonLoaderPath
            ? Path.Combine(segments)
            : null;
    }

    private static UnityModManifest Unknown { get; } = new(null, false, null, null, false, null, null);
}
