using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Relay.Infrastructure.Storage;

internal sealed record MelonLoaderArchiveFile(string SourcePath, string DestinationRelativePath);

internal sealed record MelonLoaderModMetadata(
    bool IsMod,
    bool IsFrameworkPackage,
    string ModType,
    string? Runtime,
    string? Architecture,
    IReadOnlyList<MelonLoaderArchiveFile> Files,
    string? MetadataError);

internal sealed record MelonLoaderInstallation(
    bool IsInstalled,
    string? Version,
    string? Architecture,
    bool HasCore,
    bool HasProxy);

internal static class MelonLoaderInspector
{
    private const long MaximumAssemblyMetadataSize = 64L * 1024 * 1024;
    private static readonly HashSet<string> LoaderFolders =
        new(["MelonLoader"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ModFolders =
        new(["Mods", "Plugins", "UserLibs"], StringComparer.OrdinalIgnoreCase);

    private sealed record AssemblyFacts(
        string? Name,
        Version? Version,
        IReadOnlyList<string> References,
        string? Architecture);

    public static MelonLoaderInstallation DetectInstallation(
        string installPath,
        string? executablePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installPath);
        var root = Path.GetFullPath(installPath);
        var melonRoot = Path.Combine(root, "MelonLoader");
        var corePath = Path.Combine(melonRoot, "MelonLoader.dll");
        var coreFacts = File.Exists(corePath) ? TryReadAssemblyFacts(corePath) : null;
        var hasCore = string.Equals(coreFacts?.Name, "MelonLoader", StringComparison.OrdinalIgnoreCase);
        var version = hasCore ? coreFacts?.Version?.ToString() : null;
        var proxyPath = Path.Combine(root, "version.dll");
        var proxyArchitecture = File.Exists(proxyPath) ? TryReadArchitecture(proxyPath) : null;
        var hasProxy = proxyArchitecture is "x86" or "x64";
        var architecture = hasProxy ? proxyArchitecture : null;
        if (architecture is null && !string.IsNullOrWhiteSpace(executablePath)
            && File.Exists(executablePath))
        {
            architecture = TryReadArchitecture(executablePath);
        }

        return new MelonLoaderInstallation(
            hasCore && hasProxy,
            version,
            architecture,
            hasCore,
            hasProxy);
    }

    public static MelonLoaderModMetadata InspectModDirectory(
        string workDirectory,
        UnityModManifest? manifest = null)
    {
        if (!Directory.Exists(workDirectory))
            return UnknownMod();

        manifest ??= UnityModManifestInspector.Inspect(workDirectory);
        var manifestConfirmsMelonLoader =
            manifest.Loader == "MelonLoader" && !manifest.HasConflictingLoaders;
        var files = Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories)
            .ToArray();
        var factsByPath = files
            .Where(path => Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(path => (Path: path, Facts: TryReadAssemblyFacts(path)))
            .Where(item => item.Facts is not null)
            .ToDictionary(item => item.Path, item => item.Facts!, StringComparer.OrdinalIgnoreCase);

        var pluginAssemblies = factsByPath
            .Where(item => item.Value.References.Any(IsMelonLoaderReference)
                && !IsLoaderAssembly(item.Value.Name))
            .ToArray();
        var manifestPluginPaths = manifestConfirmsMelonLoader
            ? files.Where(path =>
                    Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)
                    && !IsFrameworkFile(workDirectory, path))
                .ToArray()
            : [];
        var hasModLayout = files.Any(path => IsUnderMelonLoaderModFolder(workDirectory, path));
        var hasFrameworkFiles = files.Any(path =>
            Path.GetFileName(path).Equals("version.dll", StringComparison.OrdinalIgnoreCase)
            || IsUnderLoaderFolder(workDirectory, path))
            || factsByPath.Values.Any(facts => IsLoaderAssembly(facts.Name));

        if (pluginAssemblies.Length == 0 && manifestPluginPaths.Length == 0 && !hasModLayout)
        {
            return new MelonLoaderModMetadata(
                false,
                hasFrameworkFiles,
                hasFrameworkFiles ? "MelonLoader Framework" : "Nierozpoznany",
                null,
                null,
                [],
                null);
        }

        var runtimes = pluginAssemblies
            .SelectMany(item => item.Value.References)
            .Select(GetRuntime)
            .Where(runtime => runtime is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var runtimeConflictsWithManifest = manifest.Runtime is not null
            && runtimes.Length == 1
            && !manifest.Runtime.Equals(runtimes[0], StringComparison.OrdinalIgnoreCase);
        var resolvedRuntime = runtimes.Length == 1 && !runtimeConflictsWithManifest
            ? runtimes[0]
            : runtimes.Length == 0 && !manifest.HasConflictingRuntimes
                ? manifest.Runtime
                : null;
        var architectures = pluginAssemblies
            .Select(item => item.Value.Architecture)
            .Where(architecture => architecture is not null and not "AnyCPU")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var manifestLoaderConflict = manifest.HasConflictingLoaders
            || (manifest.Loader is not null
                && !manifest.Loader.Equals("MelonLoader", StringComparison.OrdinalIgnoreCase));
        var metadataError = manifestLoaderConflict
            ? "Manifest i struktura archiwum wskazują różne Mod Loadery."
            : runtimes.Length > 1
                ? "Archiwum zawiera biblioteki MelonLoader Mono i IL2CPP."
                : architectures.Length > 1
                    ? "Archiwum zawiera biblioteki x86 i x64 bez odrębnych folderów."
                    : runtimeConflictsWithManifest || manifest.HasConflictingRuntimes
                        ? "Manifest i metadane DLL wskazują różne Unity runtime'y."
                        : null;
        var pluginDirectories = pluginAssemblies
            .Select(item => Path.GetDirectoryName(item.Key)!)
            .Concat(manifestPluginPaths.Select(path => Path.GetDirectoryName(path)!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var manifestTarget = manifest.TargetPath is { } targetPath
            && !targetPath.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase)
                ? targetPath
                : "Mods";
        var deployableFiles = new List<MelonLoaderArchiveFile>();
        foreach (var source in files)
        {
            if (IsFrameworkFile(workDirectory, source))
                continue;

            var relativePath = Path.GetRelativePath(workDirectory, source);
            var segments = relativePath.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var melonIndex = Array.FindIndex(
                segments,
                segment => segment.Equals("MelonLoader", StringComparison.OrdinalIgnoreCase));
            if (melonIndex >= 0)
            {
                if (segments.Length <= melonIndex + 1
                    || !ModFolders.Contains(segments[melonIndex + 1]))
                {
                    continue;
                }
                relativePath = Path.Combine(segments.Skip(melonIndex + 1).ToArray());
            }
            else if (!ModFolders.Contains(segments[0]))
            {
                var belongsToPlugin = pluginDirectories.Any(directory =>
                    string.Equals(directory, Path.GetDirectoryName(source), StringComparison.OrdinalIgnoreCase)
                    || IsDescendantOf(directory, Path.GetDirectoryName(source)!));
                if (!belongsToPlugin)
                    continue;
                relativePath = Path.Combine(manifestTarget, relativePath);
            }

            deployableFiles.Add(new MelonLoaderArchiveFile(source, relativePath));
        }

        var modType = "MelonLoader Mod";
        if (resolvedRuntime is not null)
            modType += $" · {resolvedRuntime}";
        if (architectures.Length == 1)
            modType += $" · {architectures[0]}";

        return new MelonLoaderModMetadata(
            true,
            hasFrameworkFiles,
            modType,
            resolvedRuntime,
            architectures.Length == 1 ? architectures[0] : null,
            deployableFiles,
            metadataError);
    }

    public static string? GetCompatibilityError(
        MelonLoaderModMetadata mod,
        MelonLoaderInstallation installation)
    {
        if (mod.MetadataError is not null)
            return mod.MetadataError;
        if (!installation.IsInstalled)
            return "Nie wykryto kompletnego MelonLoadera (MelonLoader.dll i version.dll) w wybranym folderze gry.";
        if (mod.Architecture is not null and not "AnyCPU"
            && mod.Architecture is not ("x86" or "x64"))
        {
            return $"Architektura moda ({mod.Architecture}) nie jest obsługiwana; wymagane jest x86 lub x64.";
        }
        if (mod.Architecture is "x86" or "x64"
            && installation.Architecture is not ("x86" or "x64"))
        {
            return "Nie udało się potwierdzić architektury istniejącego MelonLoadera.";
        }
        if (mod.Architecture is not null and not "AnyCPU"
            && installation.Architecture is not null and not "AnyCPU"
            && !mod.Architecture.Equals(installation.Architecture, StringComparison.OrdinalIgnoreCase))
        {
            return $"Mod jest przeznaczony dla {mod.Architecture}, a wykryto instalację MelonLoader {installation.Architecture}.";
        }
        return null;
    }

    private static bool IsFrameworkFile(string root, string path)
    {
        var fileName = Path.GetFileName(path);
        if (fileName.Equals("version.dll", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase))
            return true;
        var segments = Path.GetRelativePath(root, path)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (IsUnderLoaderFolder(root, path))
        {
            return segments.Length < 2 || !ModFolders.Contains(segments[1]);
        }
        return Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)
            && IsLoaderAssembly(TryReadAssemblyFacts(path)?.Name);
    }

    private static bool IsUnderLoaderFolder(string root, string path) =>
        Path.GetRelativePath(root, path)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => LoaderFolders.Contains(segment));

    private static bool IsUnderMelonLoaderModFolder(string root, string path)
    {
        var segments = Path.GetRelativePath(root, path)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (LoaderFolders.Contains(segments[index])
                && ModFolders.Contains(segments[index + 1]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsDescendantOf(string parent, string candidate)
    {
        var relative = Path.GetRelativePath(parent, candidate);
        return !Path.IsPathRooted(relative)
            && relative != "."
            && !relative.Equals("..", StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsLoaderAssembly(string? name) =>
        name is not null
        && (name.Equals("MelonLoader", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("MelonLoader.", StringComparison.OrdinalIgnoreCase));

    private static bool IsMelonLoaderReference(string name) =>
        name.Equals("MelonLoader", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("MelonLoader.", StringComparison.OrdinalIgnoreCase);

    private static string? GetRuntime(string name)
    {
        if (name.StartsWith("Il2CppInterop.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("UnhollowerBaseLib", StringComparison.OrdinalIgnoreCase))
        {
            return "IL2CPP";
        }
        return null;
    }

    private static string? TryReadArchitecture(string path) =>
        TryReadAssemblyFacts(path)?.Architecture;

    private static AssemblyFacts? TryReadAssemblyFacts(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaximumAssemblyMetadataSize)
                return null;
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var architecture = GetArchitecture(pe);
            if (!pe.HasMetadata)
                return new AssemblyFacts(null, null, [], architecture);

            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
                return new AssemblyFacts(null, null, [], architecture);
            var definition = metadata.GetAssemblyDefinition();
            var references = metadata.AssemblyReferences
                .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
                .ToArray();
            return new AssemblyFacts(
                metadata.GetString(definition.Name),
                definition.Version,
                references,
                architecture);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException
                or BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? GetArchitecture(PEReader pe)
    {
        return pe.PEHeaders.CoffHeader.Machine switch
        {
            Machine.Amd64 => "x64",
            Machine.Arm64 => "ARM64",
            Machine.I386 when pe.PEHeaders.CorHeader is { } header
                && (header.Flags & CorFlags.ILOnly) != 0
                && (header.Flags & (CorFlags.Requires32Bit | CorFlags.Prefers32Bit)) == 0 => "AnyCPU",
            Machine.I386 => "x86",
            _ => null
        };
    }

    private static MelonLoaderModMetadata UnknownMod() =>
        new(false, false, "Nierozpoznany", null, null, [], null);
}
