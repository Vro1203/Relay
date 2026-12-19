using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Relay.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;

namespace Relay.Infrastructure.Storage;

internal sealed record BepInExArchiveFile(string SourcePath, string DestinationRelativePath);

internal sealed record BepInExModMetadata(
    bool IsMod,
    bool IsFrameworkPackage,
    string ModType,
    int? RequiredMajorVersion,
    string? Runtime,
    string? Architecture,
    IReadOnlyList<BepInExArchiveFile> Files,
    string? MetadataError);

internal static class BepInExInspector
{
    private const int MaximumAssemblyMetadataSize = 64 * 1024 * 1024;

    private sealed record AssemblyFacts(
        string? Name,
        Version? Version,
        IReadOnlyList<(string Name, Version Version)> References,
        string? Architecture);

    public static BepInExInstallation DetectInstallation(string installPath, string? executablePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installPath);
        var root = Path.GetFullPath(installPath);
        var bepinexRoot = Path.Combine(root, "BepInEx");
        var core = Path.Combine(bepinexRoot, "core");
        var coreFiles = Directory.Exists(core)
            ? Directory.EnumerateFiles(core, "*", SearchOption.TopDirectoryOnly).ToArray()
            : [];
        var recognizedCore = coreFiles
            .Where(path => IsBepInExLibrary(Path.GetFileName(path)))
            .FirstOrDefault(path => TryReadAssemblyFacts(path)?.Version is not null);
        var hasCore = recognizedCore is not null;

        var version = coreFiles
            .Where(path => IsVersionLibrary(Path.GetFileName(path)))
            .OrderBy(path => VersionPriority(Path.GetFileName(path)))
            .Select(TryReadAssemblyVersion)
            .FirstOrDefault(candidate => candidate is not null);
        var versionText = version?.ToString();
        var runtimeMarkers = coreFiles.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasMono = runtimeMarkers.Contains("BepInEx.Unity.Mono.dll");
        var hasIl2Cpp = runtimeMarkers.Contains("BepInEx.Unity.IL2CPP.dll")
            || runtimeMarkers.Contains("Il2CppInterop.Runtime.dll")
            || runtimeMarkers.Contains("UnhollowerBaseLib.dll");
        var runtime = hasMono && hasIl2Cpp
            ? "Mono/IL2CPP"
            : hasMono
                ? "Mono"
                : hasIl2Cpp
                    ? "IL2CPP"
                    : version?.Major == 5 && hasCore
                        ? "Mono"
                        : null;

        var proxyPath = Path.Combine(root, "winhttp.dll");
        var doorstopConfigPath = Path.Combine(root, "doorstop_config.ini");
        var hasProxy = File.Exists(proxyPath);
        var hasDoorstopConfig = File.Exists(doorstopConfigPath);
        var architecture = hasProxy ? TryReadArchitecture(proxyPath) : null;
        if (architecture is null
            && !string.IsNullOrWhiteSpace(executablePath)
            && File.Exists(executablePath))
        {
            architecture = TryReadArchitecture(executablePath);
        }

        return new BepInExInstallation
        {
            IsInstalled = hasCore && (hasProxy || hasDoorstopConfig),
            Version = versionText,
            MajorVersion = version?.Major,
            Runtime = runtime,
            Architecture = architecture,
            HasCore = hasCore,
            HasPlugins = Directory.Exists(Path.Combine(bepinexRoot, "plugins")),
            HasPatchers = Directory.Exists(Path.Combine(bepinexRoot, "patchers")),
            HasConfig = Directory.Exists(Path.Combine(bepinexRoot, "config")),
            HasWinHttpProxy = hasProxy,
            HasDoorstopConfig = hasDoorstopConfig
        };
    }

    internal static string? ReadVerifiedCoreVersion(string installPath)
    {
        var core = Path.Combine(Path.GetFullPath(installPath), "BepInEx", "core");
        if (!Directory.Exists(core))
            return null;

        foreach (var path in Directory.EnumerateFiles(core, "*", SearchOption.TopDirectoryOnly)
                     .Where(path => IsVersionLibrary(Path.GetFileName(path)))
                     .OrderBy(path => VersionPriority(Path.GetFileName(path))))
        {
            var facts = TryReadAssemblyFacts(path);
            if (facts?.Version is { Major: > 0 }
                && string.Equals(facts.Name, Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase))
                return facts.Version.ToString();
        }
        return null;
    }

    public static bool ArchiveContainsModLayout(string archivePath)
    {
        using IArchive archive = Path.GetExtension(archivePath).ToLowerInvariant() switch
        {
            ".rar" => RarArchive.OpenArchive(archivePath),
            ".7z" => SevenZipArchive.OpenArchive(archivePath),
            _ => ZipArchive.OpenArchive(archivePath)
        };
        foreach (var entry in archive.Entries.Where(entry => !entry.IsDirectory))
        {
            var path = entry.Key?.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(path))
                continue;

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var index = Array.FindIndex(
                segments,
                segment => segment.Equals("BepInEx", StringComparison.OrdinalIgnoreCase));
            if (index >= 0
                && segments.Length > index + 1
                && (segments[index + 1].Equals("plugins", StringComparison.OrdinalIgnoreCase)
                    || segments[index + 1].Equals("patchers", StringComparison.OrdinalIgnoreCase)
                    || segments[index + 1].Equals("config", StringComparison.OrdinalIgnoreCase)
                    || segments[index + 1].Equals("core", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)
                && entry.Size is > 0 and <= MaximumAssemblyMetadataSize)
            {
                using var source = entry.OpenEntryStream();
                using var buffer = new MemoryStream((int)entry.Size);
                var chunk = new byte[81920];
                var exceededLimit = false;
                int read;
                while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > MaximumAssemblyMetadataSize)
                    {
                        exceededLimit = true;
                        break;
                    }
                    buffer.Write(chunk, 0, read);
                }
                if (exceededLimit)
                    continue;
                buffer.Position = 0;
                if (StreamReferencesBepInEx(buffer))
                    return true;
            }
        }
        return false;
    }

    public static BepInExModMetadata InspectModDirectory(
        string workDirectory,
        UnityModManifest? manifest = null)
    {
        if (!Directory.Exists(workDirectory))
            return UnknownMod();

        manifest ??= UnityModManifestInspector.Inspect(workDirectory);
        var manifestConfirmsBepInEx = manifest.Loader == "BepInEx" && !manifest.HasConflictingLoaders;
        var files = Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories).ToArray();
        var deployableFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var candidateDlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasFrameworkFiles = false;
        var detectedKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var source in files)
        {
            var relativePath = Path.GetRelativePath(workDirectory, source);
            var segments = relativePath.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var bepinexIndex = Array.FindIndex(
                segments,
                segment => segment.Equals("BepInEx", StringComparison.OrdinalIgnoreCase));
            if (bepinexIndex >= 0 && segments.Length > bepinexIndex + 1)
            {
                var category = segments[bepinexIndex + 1];
                if (category.Equals("core", StringComparison.OrdinalIgnoreCase))
                {
                    hasFrameworkFiles = true;
                    continue;
                }

                if (TryGetModCategory(category, out var modCategory))
                {
                    var destination = Path.Combine(
                        segments.Skip(bepinexIndex).ToArray());
                    deployableFiles[destination] = source;
                    detectedKinds.Add(modCategory);
                    if (Path.GetExtension(source).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                        candidateDlls.Add(source);
                    continue;
                }

                continue;
            }

            var name = Path.GetFileName(source);
            if (name.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("doorstop_config.ini", StringComparison.OrdinalIgnoreCase))
            {
                hasFrameworkFiles = true;
            }
        }

        var dllFacts = new List<(string Path, AssemblyFacts Facts)>();
        foreach (var source in files.Where(path =>
                     Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
        {
            var facts = TryReadAssemblyFacts(source);
            if (facts is null)
                continue;

            var referencesBepInEx = facts.References.Any(reference =>
                IsBepInExAssembly(reference.Name)
                || reference.Name.StartsWith("Il2CppInterop.", StringComparison.OrdinalIgnoreCase)
                || reference.Name.Equals("UnhollowerBaseLib", StringComparison.OrdinalIgnoreCase));
            if (IsFrameworkAssembly(facts.Name))
                continue;
            if (candidateDlls.Contains(source) || referencesBepInEx)
                dllFacts.Add((source, facts));

            if (!referencesBepInEx || candidateDlls.Contains(source))
                continue;

            var relativePath = Path.GetRelativePath(workDirectory, source);
            var bepinexIndex = relativePath.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries)
                .ToList()
                .FindIndex(segment => segment.Equals("BepInEx", StringComparison.OrdinalIgnoreCase));
            if (bepinexIndex >= 0)
                continue;

            var destination = Path.Combine(
                "BepInEx",
                "plugins",
                RemoveLeadingPluginsDirectory(relativePath));
            deployableFiles[destination] = source;
            detectedKinds.Add("Plugin");
        }

        if (manifestConfirmsBepInEx)
        {
            var manifestTarget = manifest.TargetPath is { } targetPath
                && targetPath.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase)
                ? targetPath
                : Path.Combine("BepInEx", "plugins");
            var targetIsPluginDirectory = manifestTarget
                .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries)
                .TakeLast(2)
                .SequenceEqual(["BepInEx", "plugins"], StringComparer.OrdinalIgnoreCase);
            foreach (var source in files.Where(path =>
                         Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
            {
                var relativePath = Path.GetRelativePath(workDirectory, source);
                var segments = relativePath.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries);
                if (segments.Any(segment => segment.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)))
                    continue;

                deployableFiles.TryAdd(
                    Path.Combine(
                        manifestTarget,
                        targetIsPluginDirectory
                            ? RemoveLeadingPluginsDirectory(relativePath)
                            : relativePath),
                    source);
                detectedKinds.Add("Plugin");
            }
        }

        if (deployableFiles.Count == 0)
        {
            return new BepInExModMetadata(
                false,
                hasFrameworkFiles,
                hasFrameworkFiles ? "BepInEx Framework" : "Nierozpoznany",
                null,
                null,
                null,
                [],
                null);
        }

        var relevantFacts = dllFacts.Where(fact => deployableFiles.Values.Contains(
                fact.Path,
                StringComparer.OrdinalIgnoreCase))
            .Select(fact => fact.Facts)
            .ToArray();
        var requiredMajors = relevantFacts
            .SelectMany(facts => facts.References)
            .Where(reference => IsBepInExAssembly(reference.Name))
            .Select(reference => reference.Version.Major)
            .Where(major => major is 5 or 6)
            .Distinct()
            .ToArray();
        var runtimes = relevantFacts
            .SelectMany(facts => facts.References)
            .Select(reference => reference.Name)
            .Select(GetRuntime)
            .Where(value => value is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var architectures = relevantFacts
            .Select(facts => facts.Architecture)
            .Where(value => value is not null and not "AnyCPU")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var runtimesConflictWithManifest = manifest.Runtime is not null
            && runtimes.Length == 1
            && !manifest.Runtime.Equals(runtimes[0], StringComparison.OrdinalIgnoreCase);
        var manifestLoaderConflict = manifest.HasConflictingLoaders
            || (manifest.Loader is not null
                && !manifest.Loader.Equals("BepInEx", StringComparison.OrdinalIgnoreCase));
        var metadataError = manifestLoaderConflict
            ? "Manifest i struktura archiwum wskazują różne Mod Loadery."
            : requiredMajors.Length > 1
            ? "Archiwum zawiera odwołania do BepInEx 5 i 6."
            : runtimes.Length > 1
                ? "Archiwum zawiera biblioteki Mono i IL2CPP."
                : architectures.Length > 1
                    ? "Archiwum zawiera biblioteki x86 i x64 bez odrębnych folderów."
                    : runtimesConflictWithManifest || manifest.HasConflictingRuntimes
                        ? "Manifest i metadane DLL wskazują różne Unity runtime'y."
                        : null;
        var resolvedRuntime = runtimes.Length == 1 && !runtimesConflictWithManifest
            ? runtimes[0]
            : runtimes.Length == 0 && !manifest.HasConflictingRuntimes
                ? manifest.Runtime
                : null;
        var detectedKind = detectedKinds.Count == 1 ? detectedKinds.Single() : "Mod";
        var modType = $"BepInEx {detectedKind}";
        if (requiredMajors.Length == 1)
            modType = $"BepInEx {requiredMajors[0]} {detectedKind}";
        if (resolvedRuntime is not null)
            modType += $" · {resolvedRuntime}";
        if (architectures.Length == 1)
            modType += $" · {architectures[0]}";

        return new BepInExModMetadata(
            true,
            hasFrameworkFiles,
            modType,
            requiredMajors.Length == 1 ? requiredMajors[0] : null,
            resolvedRuntime,
            architectures.Length == 1 ? architectures[0] : architectures.Length > 1 ? "x86/x64" : null,
            deployableFiles.Select(pair => new BepInExArchiveFile(pair.Value, pair.Key)).ToArray(),
            metadataError);
    }

    private static string RemoveLeadingPluginsDirectory(string relativePath)
    {
        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 1
            && segments[0].Equals("plugins", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(segments[1..])
                : relativePath;
    }

    public static string? GetCompatibilityError(
        BepInExModMetadata mod,
        BepInExInstallation installation)
    {
        if (mod.MetadataError is not null)
            return mod.MetadataError;
        if (!installation.IsInstalled)
            return "Nie wykryto kompletnego BepInEx (biblioteki core i pliku startowego) w wybranym folderze gry. Zainstaluj zgodną wersję ręcznie i ponów operację.";
        if (installation.Runtime == "Mono/IL2CPP")
            return "Wykryto jednocześnie komponenty BepInEx Mono i IL2CPP; zgodności nie można potwierdzić.";
        if (mod.RequiredMajorVersion is { } requiredMajor)
        {
            if (installation.MajorVersion is not { } installedMajor)
                return $"Nie udało się odczytać wersji BepInEx wymaganej do sprawdzenia moda (BepInEx {requiredMajor}).";
            if (requiredMajor != installedMajor)
                return $"Mod wymaga BepInEx {requiredMajor}, a wykryto wersję {installation.Version ?? installedMajor.ToString()}.";
        }
        if ((mod.Runtime is "Mono" or "IL2CPP")
            && (installation.Runtime is "Mono" or "IL2CPP")
            && !mod.Runtime.Equals(installation.Runtime, StringComparison.OrdinalIgnoreCase))
        {
            return $"Mod jest przeznaczony dla {mod.Runtime}, a wykryto BepInEx dla {installation.Runtime}.";
        }
        if (mod.Architecture is not null and not "AnyCPU")
        {
            if (mod.Architecture is not ("x86" or "x64"))
                return $"Architektura moda ({mod.Architecture}) nie jest obsługiwana; wymagane jest x86 lub x64.";
            if (installation.Architecture is not null and not "AnyCPU"
                && !mod.Architecture.Equals(installation.Architecture, StringComparison.OrdinalIgnoreCase))
            {
                return $"Mod jest przeznaczony dla {mod.Architecture}, a wykryto instalację {installation.Architecture}.";
            }
        }
        return null;
    }

    private static BepInExModMetadata UnknownMod() =>
        new(false, false, "Nierozpoznany", null, null, null, [], null);

    private static bool TryGetModCategory(string name, out string category)
    {
        if (name.Equals("plugins", StringComparison.OrdinalIgnoreCase))
            category = "Plugin";
        else if (name.Equals("patchers", StringComparison.OrdinalIgnoreCase))
            category = "Patcher";
        else if (name.Equals("config", StringComparison.OrdinalIgnoreCase))
            category = "Config";
        else
        {
            category = string.Empty;
            return false;
        }
        return true;
    }

    private static bool IsBepInExAssembly(string name) =>
        name.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("BepInEx.", StringComparison.OrdinalIgnoreCase);

    private static bool IsFrameworkAssembly(string? name) =>
        name is not null
        && (name.StartsWith("BepInEx.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Il2CppInterop.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
            || name.Equals("UnhollowerBaseLib", StringComparison.OrdinalIgnoreCase));

    private static bool IsBepInExLibrary(string fileName) =>
        fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
        && (fileName.StartsWith("BepInEx.", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("BepInEx.dll", StringComparison.OrdinalIgnoreCase));

    private static bool IsVersionLibrary(string fileName) =>
        fileName.Equals("BepInEx.dll", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("BepInEx.Core.dll", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("BepInEx.Unity.Mono.dll", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("BepInEx.Unity.IL2CPP.dll", StringComparison.OrdinalIgnoreCase);

    private static string? GetRuntime(string name)
    {
        if (name.Contains("IL2CPP", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Il2CppInterop.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("UnhollowerBaseLib", StringComparison.OrdinalIgnoreCase))
            return "IL2CPP";
        if (name.Equals("BepInEx.Unity.Mono", StringComparison.OrdinalIgnoreCase))
            return "Mono";
        return null;
    }

    private static Version? TryReadAssemblyVersion(string path)
    {
        var facts = TryReadAssemblyFacts(path);
        if (facts?.Version is { Major: > 0 } version)
            return version;

        var fileVersion = FileVersionInfo.GetVersionInfo(path).FileVersion;
        return Version.TryParse(fileVersion, out var parsed) ? parsed : null;
    }

    private static int VersionPriority(string fileName) =>
        fileName.Equals("BepInEx.dll", StringComparison.OrdinalIgnoreCase) ? 0
        : fileName.Equals("BepInEx.Core.dll", StringComparison.OrdinalIgnoreCase) ? 1
        : fileName.Equals("BepInEx.Unity.Mono.dll", StringComparison.OrdinalIgnoreCase) ? 2
        : fileName.Equals("BepInEx.Unity.IL2CPP.dll", StringComparison.OrdinalIgnoreCase) ? 3
        : 10;

    private static AssemblyFacts? TryReadAssemblyFacts(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaximumAssemblyMetadataSize)
                return null;

            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                return new AssemblyFacts(null, null, [], GetArchitecture(pe));

            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
                return new AssemblyFacts(null, null, [], GetArchitecture(pe));

            var definition = metadata.GetAssemblyDefinition();
            var references = metadata.AssemblyReferences
                .Select(handle =>
                {
                    var reference = metadata.GetAssemblyReference(handle);
                    return (metadata.GetString(reference.Name), reference.Version);
                })
                .ToArray();
            return new AssemblyFacts(
                metadata.GetString(definition.Name),
                definition.Version,
                references,
                GetArchitecture(pe));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException
                or BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool StreamReferencesBepInEx(Stream stream)
    {
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!pe.HasMetadata)
                return false;
            var metadata = pe.GetMetadataReader();
            return metadata.IsAssembly
                && metadata.AssemblyReferences
                    .Select(handle => metadata.GetString(
                        metadata.GetAssemblyReference(handle).Name))
                    .Any(name => IsBepInExAssembly(name)
                        || name.StartsWith("Il2CppInterop.", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("UnhollowerBaseLib", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (
            exception is IOException or BadImageFormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string? TryReadArchitecture(string path)
    {
        var facts = TryReadAssemblyFacts(path);
        if (facts is not null)
            return facts.Architecture;
        return null;
    }

    private static string? GetArchitecture(PEReader pe)
    {
        var machine = pe.PEHeaders.CoffHeader.Machine;
        if (machine == Machine.Amd64)
            return "x64";
        if (machine == Machine.I386)
        {
            var flags = pe.PEHeaders.CorHeader?.Flags;
            return flags is not null
                && (flags.Value & CorFlags.ILOnly) != 0
                ? (flags.Value & CorFlags.Requires32Bit) != 0
                    || (flags.Value & CorFlags.Prefers32Bit) != 0
                        ? "x86"
                        : "AnyCPU"
                : "x86";
        }
        if (machine == Machine.Arm64)
            return "ARM64";
        return null;
    }
}
