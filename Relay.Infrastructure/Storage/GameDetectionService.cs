using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed partial class GameDetectionService : IGameDetectionService
{
    private const int MaximumExecutablesToInspect = 512;
    private const int MaximumDirectoryDepth = 4;
    private static readonly string[] ExcludedDirectoryNames =
    [
        "redist", "redistributables", "support", "tools", "easyanticheat", "battleye",
        "crashreporter", "crashreports", "uninstaller", "installers"
    ];
    private static readonly string[] ExcludedExecutableTerms =
    [
        "launcher", "updater", "setup", "install", "unins", "crash", "reporter",
        "crashhandler", "easyanticheat", "battleye", "redist", "prereq", "vc_redist"
    ];
    private readonly IReadOnlyList<string> _steamRoots;

    public GameDetectionService() : this(null) { }

    public GameDetectionService(IEnumerable<string>? steamRoots)
    {
        _steamRoots = steamRoots?.ToArray() ?? GetDefaultSteamRoots();
    }

    public Task<GameDetectionResult?> FindInstalledSteamGameAsync(
        string appId, CancellationToken cancellationToken = default)
    {
        if (!uint.TryParse(appId, out var numericAppId))
        {
            return Task.FromResult<GameDetectionResult?>(null);
        }

        return Task.Run(() =>
        {
            foreach (var libraryRoot in EnumerateSteamLibraryRoots(_steamRoots))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var manifestPath = Path.Combine(
                    libraryRoot, "steamapps", $"appmanifest_{numericAppId}.acf");
                if (!File.Exists(manifestPath))
                {
                    continue;
                }

                var content = File.ReadAllText(manifestPath);
                var manifestAppId = ReadKeyValue(content, "appid");
                var installDirectory = ReadKeyValue(content, "installdir");
                if (!string.Equals(manifestAppId, numericAppId.ToString(), StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(installDirectory))
                {
                    continue;
                }

                var installPath = Path.GetFullPath(Path.Combine(
                    libraryRoot, "steamapps", "common", installDirectory));
                if (!Directory.Exists(installPath))
                {
                    continue;
                }

                return new GameDetectionResult
                {
                    InstallPath = installPath,
                    SuggestedName = ReadKeyValue(content, "name") ?? new DirectoryInfo(installPath).Name,
                    Platform = "Steam",
                    SourceAppId = numericAppId.ToString(),
                    IsRecognized = true,
                    StatusMessage = "Lokalizacja znaleziona w manifeście Steam."
                };
            }

            return null;
        }, cancellationToken);
    }

    public async Task<GameDetectionResult> DetectAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = Path.GetFullPath(path.Trim());
        var selectedExecutable = File.Exists(fullPath) &&
                                 string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : null;
        if (selectedExecutable is null && !Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Nie znaleziono folderu ani pliku gry: {fullPath}");
        }

        if (File.Exists(fullPath) && selectedExecutable is null)
        {
            throw new InvalidDataException("Wybierz folder instalacji albo plik wykonywalny .exe.");
        }

        var requestedRoot = selectedExecutable is null ? fullPath : Path.GetDirectoryName(fullPath)!;
        return await Task.Run(
            () => DetectCore(requestedRoot, selectedExecutable, cancellationToken),
            cancellationToken);
    }

    private GameDetectionResult DetectCore(
        string requestedRoot,
        string? selectedExecutable,
        CancellationToken cancellationToken)
    {
        var steam = FindSteamManifest(requestedRoot);
        var epic = steam is null ? FindEpicManifest(requestedRoot) : null;
        var gog = steam is null && epic is null ? FindGogManifest(requestedRoot) : null;
        var manifest = steam ?? epic ?? gog;
        var installPath = manifest?.InstallPath ?? requestedRoot;
        var executable = selectedExecutable is not null && IsUsableExecutable(selectedExecutable)
            ? selectedExecutable
            : FindMainExecutable(installPath, manifest?.Name, cancellationToken);
        var fileInfo = executable is null ? null : FileVersionInfo.GetVersionInfo(executable);
        var folderName = new DirectoryInfo(installPath).Name;
        var suggestedName = FirstNonEmpty(
            manifest?.Name,
            fileInfo?.ProductName,
            fileInfo?.FileDescription,
            folderName,
            "Gra");
        var iconPath = FindLocalArtwork(installPath) ??
                       FindLocalSteamArtwork(installPath, steam?.AppId);

        var recognized = manifest is not null ||
                         (executable is not null && HasUsefulVersionMetadata(fileInfo));
        var status = recognized
            ? "Rozpoznano informacje z manifestu lub metadanych pliku."
            : executable is null
                ? "Nie znaleziono głównego pliku EXE. Uzupełnij dane ręcznie."
                : "Gra nie została jednoznacznie rozpoznana. Sprawdź sugerowane dane.";

        return new GameDetectionResult
        {
            InstallPath = installPath,
            SuggestedName = suggestedName,
            Platform = manifest?.Platform ?? "Nieznana",
            ExecutablePath = executable,
            Version = string.IsNullOrWhiteSpace(fileInfo?.FileVersion) ? null : fileInfo.FileVersion.Trim(),
            LocalIconPath = iconPath,
            SourceAppId = steam?.AppId,
            IsRecognized = recognized,
            StatusMessage = status
        };
    }

    private string? FindMainExecutable(
        string installPath,
        string? gameName,
        CancellationToken cancellationToken)
    {
        var candidates = EnumerateExecutableCandidates(installPath, cancellationToken);
        return candidates
            .Select(path => ScoreExecutable(path, installPath, gameName))
            .Where(candidate => candidate.Score >= 3)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.FileSize)
            .Select(candidate => candidate.Path)
            .FirstOrDefault();
    }

    private static IReadOnlyList<string> EnumerateExecutableCandidates(
        string root,
        CancellationToken cancellationToken)
    {
        var result = new List<string>();
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));

        while (pending.Count > 0 && result.Count < MaximumExecutablesToInspect)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, depth) = pending.Dequeue();
            try
            {
                foreach (var executable in Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    result.Add(executable);
                    if (result.Count >= MaximumExecutablesToInspect)
                    {
                        break;
                    }
                }

                if (depth >= MaximumDirectoryDepth)
                {
                    continue;
                }

                foreach (var child in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    if (!ExcludedDirectoryNames.Contains(
                            Path.GetFileName(child),
                            StringComparer.OrdinalIgnoreCase))
                    {
                        pending.Enqueue((child, depth + 1));
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }
        }

        return result;
    }

    private static (string Path, int Score, long FileSize) ScoreExecutable(
        string path,
        string installPath,
        string? gameName)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (ExcludedExecutableTerms.Any(term => name.Contains(term, StringComparison.OrdinalIgnoreCase)))
        {
            return (path, -100, 0);
        }

        var score = 0;
        var rootName = new DirectoryInfo(installPath).Name;
        if (NormalizeToken(name) == NormalizeToken(rootName))
        {
            score += 12;
        }
        else if (NormalizeToken(name).Contains(NormalizeToken(rootName), StringComparison.Ordinal))
        {
            score += 5;
        }

        var executableInfo = FileVersionInfo.GetVersionInfo(path);
        var metadata = string.Join(' ', executableInfo.ProductName, executableInfo.FileDescription);
        if (!string.IsNullOrWhiteSpace(gameName) &&
            NormalizeToken(metadata).Contains(NormalizeToken(gameName), StringComparison.Ordinal))
        {
            score += 12;
        }

        if (HasUsefulVersionMetadata(executableInfo))
        {
            score += 3;
        }

        var fileSize = new FileInfo(path).Length;
        if (fileSize >= 10_000_000)
        {
            score += 2;
        }

        if (path.Contains($"{Path.DirectorySeparatorChar}Binaries{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase))
        {
            score += 2;
        }

        return (path, score, fileSize);
    }

    private static bool IsUsableExecutable(string path) =>
        !ExcludedExecutableTerms.Any(term =>
            Path.GetFileNameWithoutExtension(path).Contains(term, StringComparison.OrdinalIgnoreCase));

    private static bool HasUsefulVersionMetadata(FileVersionInfo? info) =>
        info is not null &&
        (!string.IsNullOrWhiteSpace(info.ProductName) || !string.IsNullOrWhiteSpace(info.FileDescription));

    private static string NormalizeToken(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string? FindLocalArtwork(string installPath)
    {
        var candidates = new List<string>();
        foreach (var directory in EnumerateDirectories(installPath, depthLimit: 2))
        {
            try
            {
                candidates.AddRange(Directory.EnumerateFiles(directory)
                    .Where(IsSupportedImage)
                    .Where(path =>
                    {
                        var name = Path.GetFileNameWithoutExtension(path);
                        return name.Contains("icon", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("logo", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("cover", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("library", StringComparison.OrdinalIgnoreCase);
                    }));
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }
        }

        return candidates.OrderBy(path => new FileInfo(path).Length).FirstOrDefault();
    }

    private static string? FindLocalSteamArtwork(string installPath, string? appId)
    {
        if (!uint.TryParse(appId, out _))
        {
            return null;
        }

        foreach (var ancestor in GetAncestors(installPath))
        {
            if (!ancestor.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var libraryCache = Path.Combine(ancestor.FullName, "librarycache");
            if (!Directory.Exists(libraryCache))
            {
                continue;
            }

            var artwork = new[]
            {
                $"{appId}_library_600x900.jpg",
                $"{appId}_library.jpg",
                $"{appId}_header.jpg",
                $"{appId}_logo.png"
            };
            foreach (var fileName in artwork)
            {
                var candidate = Path.Combine(libraryCache, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateDirectories(string root, int depthLimit)
    {
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));
        while (pending.Count > 0)
        {
            var (directory, depth) = pending.Dequeue();
            yield return directory;
            if (depth >= depthLimit)
            {
                continue;
            }

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(directory).ToArray();
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (!ExcludedDirectoryNames.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
                {
                    pending.Enqueue((child, depth + 1));
                }
            }
        }
    }

    private static bool IsSupportedImage(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";

    private static ManifestInfo? FindSteamManifest(string path)
    {
        foreach (var ancestor in GetAncestors(path))
        {
            if (!ancestor.Name.Equals("common", StringComparison.OrdinalIgnoreCase) ||
                ancestor.Parent?.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase) != true)
            {
                continue;
            }

            var commonPath = ancestor.FullName;
            var steamAppsPath = ancestor.Parent.FullName;
            string[] manifestPaths;
            try
            {
                manifestPaths = Directory.GetFiles(steamAppsPath, "appmanifest_*.acf");
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var manifestPath in manifestPaths)
            {
                string content;
                try
                {
                    content = File.ReadAllText(manifestPath);
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                catch (IOException)
                {
                    continue;
                }

                var installDirectory = ReadKeyValue(content, "installdir");
                if (string.IsNullOrWhiteSpace(installDirectory))
                {
                    continue;
                }

                var gamePath = Path.GetFullPath(Path.Combine(commonPath, installDirectory));
                if (!IsSameOrChildPath(path, gamePath))
                {
                    continue;
                }

                return new ManifestInfo(
                    ReadKeyValue(content, "name") ?? new DirectoryInfo(gamePath).Name,
                    "Steam",
                    ReadKeyValue(content, "appid") ?? Path.GetFileNameWithoutExtension(manifestPath)["appmanifest_".Length..],
                    gamePath);
            }
        }

        return null;
    }

    private static ManifestInfo? FindEpicManifest(string path)
    {
        var manifestsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifestsPath))
        {
            return null;
        }

        string[] manifests;
        try
        {
            manifests = Directory.GetFiles(manifestsPath, "*.item");
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }

        foreach (var manifestPath in manifests)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var root = document.RootElement;
                if (!TryGetString(root, "InstallLocation", out var installLocation) ||
                    !Directory.Exists(installLocation) ||
                    !IsSameOrChildPath(path, installLocation))
                {
                    continue;
                }

                var name = TryGetString(root, "DisplayName", out var displayName)
                    ? displayName
                    : new DirectoryInfo(installLocation).Name;
                TryGetString(root, "CatalogItemId", out var catalogId);
                return new ManifestInfo(name, "Epic Games", catalogId, installLocation);
            }
            catch (JsonException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }
        }

        return null;
    }

    private static ManifestInfo? FindGogManifest(string path)
    {
        foreach (var ancestor in GetAncestors(path).Take(5))
        {
            string[] manifests;
            try
            {
                manifests = Directory.GetFiles(ancestor.FullName, "goggame-*.info");
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var manifestPath in manifests)
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                    var root = document.RootElement;
                    var name = TryGetString(root, "name", out var gameName)
                        ? gameName
                        : ancestor.Name;
                    return new ManifestInfo(name, "GOG", null, ancestor.FullName);
                }
                catch (JsonException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                catch (IOException)
                {
                    continue;
                }
            }
        }

        return null;
    }

    private static IEnumerable<DirectoryInfo> GetAncestors(string path)
    {
        var directory = new DirectoryInfo(path);
        while (directory is not null)
        {
            yield return directory;
            directory = directory.Parent;
        }
    }

    private static IReadOnlyList<string> GetDefaultSteamRoots()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Steam")
        };
        return candidates.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<string> EnumerateSteamLibraryRoots(IEnumerable<string> steamRoots)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in steamRoots)
        {
            var fullRoot = Path.GetFullPath(root);
            if (seen.Add(fullRoot))
            {
                yield return fullRoot;
            }

            var libraryFile = Path.Combine(fullRoot, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(libraryFile))
            {
                continue;
            }

            string content;
            try
            {
                content = File.ReadAllText(libraryFile);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (Match match in LibraryPathRegex().Matches(content))
            {
                var libraryPath = Regex.Unescape(match.Groups[1].Value);
                if (Directory.Exists(libraryPath) && seen.Add(Path.GetFullPath(libraryPath)))
                {
                    yield return libraryPath;
                }
            }
        }
    }

    private static bool IsSameOrChildPath(string path, string root)
    {
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith(
                   normalizedRoot + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadKeyValue(string content, string key)
    {
        var match = KeyValueRegex(key).Match(content);
        return match.Success ? Regex.Unescape(match.Groups[1].Value) : null;
    }

    private static bool TryGetString(JsonElement root, string propertyName, out string value)
    {
        if (root.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        value = string.Empty;
        return false;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.First(value => !string.IsNullOrWhiteSpace(value))!.Trim();

    private static Regex KeyValueRegex(string key)
    {
        var escapedKey = Regex.Escape(key);
        return new Regex(
            $"\"{escapedKey}\"\\s*\"((?:\\\\.|[^\"])*)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));
    }

    [GeneratedRegex("\"path\"\\s*\"((?:\\\\.|[^\"])*)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LibraryPathRegex();

    private sealed record ManifestInfo(string Name, string Platform, string? AppId, string InstallPath);
}
