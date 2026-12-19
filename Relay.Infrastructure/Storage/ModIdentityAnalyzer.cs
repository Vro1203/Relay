using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public static class ModIdentityAnalyzer
{
    private const int MaximumManifestBytes = 256 * 1024;
    private const long MaximumAssemblyBytes = 64L * 1024 * 1024;
    private const int MaximumFilesToInspect = 512;

    private sealed record PackageMetadata(
        string? OriginalId,
        string? Name,
        string? Author,
        string? Version,
        string? SourceOrigin,
        string MetadataSource,
        string Engine,
        string? Loader,
        string? Runtime,
        IReadOnlyList<string> SupportedGames);

    private sealed record AssemblyMetadata(
        IReadOnlyList<string> References,
        IReadOnlyList<ModPluginIdentity> Plugins,
        string? Runtime,
        string? Loader,
        IReadOnlyList<ModDependencyDeclaration> DependencyDeclarations,
        IReadOnlyList<string> DependencyDiagnostics,
        bool HasRecognizedLoaderMetadata);

    public static async Task<ModIdentity> AnalyzeAsync(
        Game game,
        Guid relayModId,
        string archivePath,
        string extractedDirectory,
        CancellationToken cancellationToken = default,
        string? metadataManifestPath = null,
        string? signatureDirectory = null,
        string? knownArchiveSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);

        var archiveInfo = new FileInfo(archivePath);
        if (!archiveInfo.Exists)
            throw new FileNotFoundException("Nie znaleziono archiwum moda do analizy tożsamości.", archivePath);

        var archiveHash = IsSha256(knownArchiveSha256)
            ? knownArchiveSha256!.ToLowerInvariant()
            : await CalculateSha256Async(archivePath, cancellationToken);

        var warnings = new List<string>();
        var contentHash = await CalculateContentHashAsync(
            extractedDirectory,
            archiveHash,
            warnings,
            cancellationToken);
        var contentSignature = CalculateWorkContentSignature(
            signatureDirectory ?? extractedDirectory,
            warnings,
            cancellationToken);
        var manifests = ReadManifestMetadata(
            extractedDirectory,
            warnings,
            cancellationToken,
            metadataManifestPath);
        var manifestDependencyAnalysis = await ModDependencyAnalyzer.AnalyzeAsync(
            game.EngineName,
            archivePath,
            extractedDirectory,
            metadataManifestPath,
            cancellationToken);
        var plugins = new List<ModPluginIdentity>();
        var pluginFiles = ReadUnrealPlugins(extractedDirectory, warnings, cancellationToken);
        plugins.AddRange(pluginFiles);
        var assemblyDependencyDiagnostics = new List<string>();
        var assemblyFiles = ReadAssemblies(
            extractedDirectory,
            warnings,
            assemblyDependencyDiagnostics,
            IsUnityEngine(game.EngineName),
            cancellationToken);
        plugins.AddRange(assemblyFiles
            .SelectMany(item => item.Plugins));
        var dependencyAnalysis = ModDependencyAnalyzer.MergeUnityAnalysis(
            manifestDependencyAnalysis,
            assemblyFiles.SelectMany(item => item.DependencyDeclarations),
            assemblyFiles.SelectMany(item => item.DependencyDiagnostics)
                .Concat(assemblyDependencyDiagnostics),
            assemblyFiles.Count(item => item.HasRecognizedLoaderMetadata)) with
        {
            AnalyzedAt = DateTimeOffset.UtcNow
        };

        var distinctManifests = manifests
            .DistinctBy(item => $"{item.OriginalId}\u001f{item.Version}\u001f{item.MetadataSource}")
            .ToArray();
        var hasAmbiguousManifests = distinctManifests.Length > 1;
        if (hasAmbiguousManifests)
            warnings.Add("Zawartość zawiera sprzeczne manifesty pakietu.");

        var package = hasAmbiguousManifests ? null : distinctManifests.SingleOrDefault();
        var engine = ResolveEngine(game.EngineName, package?.Engine, pluginFiles.Count > 0, assemblyFiles);
        var uePlugins = pluginFiles;
        var packagePlugin = uePlugins.Count == 1 ? uePlugins[0] : null;
        var packageOriginalId = package?.OriginalId ?? packagePlugin?.OriginalId;
        var packageName = package?.Name ?? packagePlugin?.Name;
        var packageAuthor = package?.Author ?? packagePlugin?.Author;
        var packageVersion = package?.Version ?? packagePlugin?.Version;
        var loaderCandidates = assemblyFiles.Select(item => item.Loader)
            .Concat(plugins.Select(item =>
                item.MetadataSource.Contains("BepInPlugin", StringComparison.OrdinalIgnoreCase)
                    ? "BepInEx"
                    : item.MetadataSource.Contains("MelonInfo", StringComparison.OrdinalIgnoreCase)
                        || item.MetadataSource.Contains("MelonID", StringComparison.OrdinalIgnoreCase)
                            ? "MelonLoader"
                            : null))
            .Append(package?.Loader);
        var runtimeCandidates = assemblyFiles.Select(item => item.Runtime).Append(package?.Runtime);
        var loader = ResolveSingle(loaderCandidates);
        var runtime = ResolveSingle(runtimeCandidates);
        if (loaderCandidates.Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            warnings.Add("Metadane wskazują różne wymagane Mod Loadery.");
        if (runtimeCandidates.Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            warnings.Add("Metadane wskazują różne Unity runtime'y.");
        var metadataSource = package?.MetadataSource
            ?? packagePlugin?.MetadataSource
            ?? (plugins.Count > 0 ? "DLL metadata" : string.Empty);
        var confidence = !string.IsNullOrWhiteSpace(packageOriginalId)
            ? ModIdentityConfidence.Confirmed
            : !string.IsNullOrWhiteSpace(packageName)
                ? ModIdentityConfidence.Inferred
                : ModIdentityConfidence.Unknown;

        var distinctPluginIds = plugins
            .GroupBy(item => $"{item.OriginalId}\u001f{item.Name}\u001f{item.Version}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var supportedGames = manifests.SelectMany(item => item.SupportedGames)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ModIdentity
        {
            RelayModId = relayModId,
            GameId = game.Id,
            OriginalId = packageOriginalId,
            Name = packageName,
            Author = packageAuthor,
            Version = packageVersion,
            Engine = engine,
            RequiredModLoader = loader,
            Runtime = runtime,
            SourceOrigin = package?.SourceOrigin,
            ContentSha256 = contentHash,
            ArchiveSha256 = archiveHash,
            WorkContentSignature = contentSignature,
            AnalyzedArchiveSize = archiveInfo.Length,
            AnalyzedArchiveLastWriteUtc = new DateTimeOffset(archiveInfo.LastWriteTimeUtc, TimeSpan.Zero),
            MetadataSource = metadataSource,
            Confidence = confidence,
            MetadataWarning = warnings.Count == 0 ? null : string.Join(Environment.NewLine, warnings.Distinct()),
            SupportedGames = supportedGames,
            Plugins = distinctPluginIds,
            DependencyAnalysis = dependencyAnalysis
        };
    }

    public static bool IsCurrent(ModIdentity? identity, Mod mod)
    {
        if (identity is null
            || identity.RelayModId != mod.Id
            || identity.GameId != mod.GameId
            || identity.DependencyAnalysis.Status is ModDependencyAnalysisStatus.NotAnalyzed
                or ModDependencyAnalysisStatus.Analyzing
            || identity.MetadataSource.Contains("Thunderstore", StringComparison.OrdinalIgnoreCase)
                && identity.DependencyAnalysis.ManifestCount == 0
            || string.IsNullOrWhiteSpace(mod.ArchivePath))
        {
            return false;
        }

        try
        {
            var archive = new FileInfo(mod.ArchivePath);
            return archive.Exists
                && identity.AnalyzedArchiveSize == archive.Length
                && identity.AnalyzedArchiveLastWriteUtc.UtcTicks == archive.LastWriteTimeUtc.Ticks
                && string.Equals(identity.WorkContentSignature,
                    CalculateWorkContentSignature(GetWorkDirectory(mod), [], CancellationToken.None),
                    StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static bool IsArchiveCurrent(ModIdentity? identity, Mod mod)
    {
        if (identity is null
            || identity.RelayModId != mod.Id
            || identity.GameId != mod.GameId
            || string.IsNullOrWhiteSpace(mod.ArchivePath))
            return false;

        try
        {
            var archive = new FileInfo(mod.ArchivePath);
            return archive.Exists
                && identity.AnalyzedArchiveSize == archive.Length
                && identity.AnalyzedArchiveLastWriteUtc.UtcTicks == archive.LastWriteTimeUtc.Ticks;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal static async Task<bool> IsContentCurrentAsync(
        Mod mod,
        CancellationToken cancellationToken)
    {
        var identity = mod.Identity;
        if (identity is null
            || string.IsNullOrWhiteSpace(mod.ArchivePath)
            || !IsSha256(identity.ArchiveSha256)
            || !IsSha256(identity.ContentSha256))
        {
            return false;
        }

        try
        {
            var modDirectory = Path.GetDirectoryName(Path.GetFullPath(mod.ArchivePath!))!;
            ModLibraryService.EnsureNoReparsePoints(modDirectory, mod.ArchivePath!);
            var workDirectory = GetWorkDirectory(mod);
            ModLibraryService.EnsureNoReparsePoints(modDirectory, workDirectory);
            var files = Directory.Exists(workDirectory)
                ? RelayShieldService.EnumerateScanFiles(workDirectory, cancellationToken)
                    .Take(MaximumFilesToInspect + 1)
                    .OrderBy(path => Path.GetRelativePath(workDirectory, path), StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : [];
            if (files.Length > MaximumFilesToInspect)
                return false;
            if (!IsCurrent(identity, mod))
                return false;

            var archiveHash = await CalculateSha256Async(mod.ArchivePath, cancellationToken);
            if (!archiveHash.Equals(identity.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                return false;

            var contentHash = await CalculateContentHashForFilesAsync(
                workDirectory, archiveHash, files, cancellationToken);
            return contentHash.Equals(identity.ContentSha256, StringComparison.OrdinalIgnoreCase)
                && IsCurrent(identity, mod);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<string> CalculateContentHashAsync(
        string root,
        string archiveHash,
        ICollection<string> warnings,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
            return archiveHash;

        var files = EnumerateFiles(root, warnings, cancellationToken)
            .OrderBy(path => Path.GetRelativePath(root, path), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return await CalculateContentHashForFilesAsync(root, archiveHash, files, cancellationToken);
    }

    private static async Task<string> CalculateContentHashForFilesAsync(
        string root,
        string archiveHash,
        IReadOnlyList<string> files,
        CancellationToken cancellationToken)
    {
        if (files.Count == 0)
            return archiveHash;

        using var contentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(root, path).Replace('\\', '/');
            contentHash.AppendData(Encoding.UTF8.GetBytes(relativePath));
            contentHash.AppendData([0]);
            ModLibraryService.EnsureNoReparsePoints(root, path);
            await using var stream = File.OpenRead(path);
            contentHash.AppendData(await SHA256.HashDataAsync(stream, cancellationToken));
            contentHash.AppendData([0x0A]);
        }
        return Convert.ToHexString(contentHash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string CalculateWorkContentSignature(
        string root,
        ICollection<string> warnings,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("missing"))).ToLowerInvariant();

        var files = EnumerateFiles(root, warnings, cancellationToken)
            .OrderBy(path => Path.GetRelativePath(root, path), StringComparer.OrdinalIgnoreCase);
        using var signature = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            var entry = $"{Path.GetRelativePath(root, path).Replace('\\', '/')}|{info.Length}|{info.LastWriteTimeUtc.Ticks}\n";
            signature.AppendData(Encoding.UTF8.GetBytes(entry));
        }
        return Convert.ToHexString(signature.GetHashAndReset()).ToLowerInvariant();
    }

    private static string GetWorkDirectory(Mod mod)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(mod.ArchivePath!))
            ?? throw new InvalidDataException("Nie można ustalić katalogu archiwum moda.");
        var workRoot = Path.Combine(parent, "_work");
        if (!mod.ModType.StartsWith("Relay Managed Loader:", StringComparison.OrdinalIgnoreCase))
            return workRoot;
        return Path.Combine(workRoot, Path.GetFileNameWithoutExtension(mod.ArchivePath!));
    }

    private static IReadOnlyList<PackageMetadata> ReadManifestMetadata(
        string root,
        ICollection<string> warnings,
        CancellationToken cancellationToken,
        string? extraManifestPath)
    {
        if (!Directory.Exists(root))
            return [];

        var result = new List<PackageMetadata>();
        var manifestPaths = EnumerateFiles(root, warnings, cancellationToken)
            .Where(path => Path.GetFileName(path).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (!string.IsNullOrWhiteSpace(extraManifestPath)
            && File.Exists(extraManifestPath)
            && !manifestPaths.Contains(extraManifestPath, StringComparer.OrdinalIgnoreCase))
        {
            manifestPaths.Add(extraManifestPath);
        }

        foreach (var path in manifestPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length > MaximumManifestBytes)
                {
                    warnings.Add($"Pominięto zbyt duży manifest: {Path.GetFileName(path)}.");
                    continue;
                }

                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    continue;

                var rootElement = document.RootElement;
                var ns = ReadString(rootElement, "namespace");
                var name = ReadString(rootElement, "name");
                var version = ReadString(rootElement, "version_number");
                var author = ReadString(rootElement, "author");
                var website = ReadString(rootElement, "website_url");
                var runtime = ReadRuntime(rootElement);
                var loader = ReadLoader(rootElement);
                var supportedGames = ReadSupportedGames(rootElement);

                if (!IsNestedGodotManifest(root, path)
                    && LooksLikeThunderstoreManifest(rootElement, name, version))
                {
                    var separator = string.IsNullOrWhiteSpace(ns)
                        ? name!.IndexOf('-', StringComparison.Ordinal)
                        : -1;
                    var hasInlineNamespace = separator > 0 && separator < name!.Length - 1;
                    var packageId = !string.IsNullOrWhiteSpace(ns)
                        ? $"{ns}-{name}"
                        : name!;
                    result.Add(new PackageMetadata(
                        packageId,
                        hasInlineNamespace ? name![(separator + 1)..] : name!,
                        hasInlineNamespace ? name![..separator] : author,
                        version,
                        string.IsNullOrWhiteSpace(website) ? null : website,
                        "manifest.json (Thunderstore)",
                        loader is null ? "Unknown" : "UN",
                        loader,
                        runtime,
                        supportedGames));
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(ns) && !string.IsNullOrWhiteSpace(name))
                {
                    result.Add(new PackageMetadata(
                        $"{ns}-{name}",
                        name,
                        author,
                        version,
                        "Godot",
                        "manifest.json (namespace/name)",
                        "GE",
                        loader,
                        runtime,
                        supportedGames));
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(version))
                {
                    var separator = name.IndexOf('-', StringComparison.Ordinal);
                    var hasNamespace = separator > 0 && separator < name.Length - 1;
                    result.Add(new PackageMetadata(
                        name,
                        hasNamespace ? name[(separator + 1)..] : name,
                        hasNamespace ? name[..separator] : author,
                        version,
                        string.IsNullOrWhiteSpace(website) ? null : website,
                        "manifest.json (Thunderstore)",
                        loader is null ? "Unknown" : "UN",
                        loader,
                        runtime,
                        supportedGames));
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
                warnings.Add($"Nie można odczytać manifestu {Path.GetFileName(path)}: {exception.Message}");
            }
        }
        return result;
    }

    private static bool LooksLikeThunderstoreManifest(
        JsonElement root,
        string? name,
        string? version) =>
        !string.IsNullOrWhiteSpace(name)
        && !string.IsNullOrWhiteSpace(version)
        && (TryGetProperty(root, "dependencies", out _)
            || ReadString(root, "website_url") is not null
            || ReadString(root, "websiteUrl") is not null);

    private static bool IsNestedGodotManifest(string root, string path) =>
        Path.GetRelativePath(root, path)
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.Equals("mods-unpacked", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ModPluginIdentity> ReadUnrealPlugins(
        string root,
        ICollection<string> warnings,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
            return [];

        var result = new List<ModPluginIdentity>();
        foreach (var path in EnumerateFiles(root, warnings, cancellationToken)
                     .Where(path => Path.GetExtension(path).Equals(".uplugin", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length > MaximumManifestBytes)
                {
                    warnings.Add($"Pominięto zbyt duży plik .uplugin: {Path.GetFileName(path)}.");
                    continue;
                }

                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    continue;

                var rootElement = document.RootElement;
                var internalName = Path.GetFileNameWithoutExtension(path);
                result.Add(new ModPluginIdentity
                {
                    OriginalId = internalName,
                    Name = ReadString(rootElement, "FriendlyName") ?? internalName,
                    Author = ReadString(rootElement, "CreatedBy"),
                    Version = ReadString(rootElement, "VersionName")
                        ?? ReadNumberAsString(rootElement, "Version"),
                    MetadataSource = Path.GetFileName(path) + " (.uplugin)",
                    Confidence = ModIdentityConfidence.Confirmed
                });
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
                warnings.Add($"Nie można odczytać pliku {Path.GetFileName(path)}: {exception.Message}");
            }
        }
        return result;
    }

    private static IReadOnlyList<AssemblyMetadata> ReadAssemblies(
        string root,
        ICollection<string> warnings,
        ICollection<string> dependencyDiagnostics,
        bool collectDependencyErrors,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
            return [];

        var result = new List<AssemblyMetadata>();
        var dllPaths = EnumerateFiles(root, warnings, cancellationToken)
            .Where(path => Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var packageAssemblyNames = dllPaths
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in dllPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length > MaximumAssemblyBytes)
                {
                    warnings.Add($"Pominięto zbyt duży plik DLL: {Path.GetFileName(path)}.");
                    if (collectDependencyErrors)
                        dependencyDiagnostics.Add($"Pominięto zbyt duży plik DLL podczas analizy zależności: {Path.GetFileName(path)}.");
                    continue;
                }

                using var stream = File.OpenRead(path);
                using var peReader = new PEReader(stream);
                if (!peReader.HasMetadata)
                    continue;

                var metadata = peReader.GetMetadataReader();
                if (!metadata.IsAssembly)
                    continue;

                var assembly = metadata.GetAssemblyDefinition();
                var assemblyName = metadata.GetString(assembly.Name);
                packageAssemblyNames.Add(assemblyName);
                var references = metadata.AssemblyReferences
                    .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
                    .ToArray();
                var pluginIdentities = ReadPluginIdentities(
                    metadata,
                    references,
                    assemblyName);
                var dependencyScan = ModUnityDependencyAnalyzer.Analyze(
                    metadata,
                    assemblyName,
                    Path.GetRelativePath(root, path),
                    packageAssemblyNames,
                    pluginIdentities);
                foreach (var diagnostic in dependencyScan.Diagnostics)
                    warnings.Add(diagnostic);
                var loader = ResolveLoader(references);
                var runtime = ResolveRuntime(references);
                result.Add(new AssemblyMetadata(
                    references,
                    pluginIdentities,
                    runtime,
                    loader,
                    dependencyScan.Declarations,
                    dependencyScan.Diagnostics,
                    dependencyScan.HasRecognizedLoaderMetadata));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException
                    or BadImageFormatException or InvalidOperationException or ArgumentException)
            {
                warnings.Add($"Nie można odczytać metadanych DLL {Path.GetFileName(path)}.");
                if (collectDependencyErrors)
                    dependencyDiagnostics.Add(
                        $"Nie można odczytać metadanych DLL podczas analizy zależności {Path.GetFileName(path)}: {exception.Message}");
            }
        }
        return result.Select(assembly => assembly with
        {
            DependencyDeclarations = assembly.DependencyDeclarations
                .Where(declaration => declaration.TargetKind != ModDependencyTargetKind.Library
                    || !declaration.Source.Contains("/AssemblyReferences/", StringComparison.Ordinal)
                    || declaration.TargetName is null
                    || !packageAssemblyNames.Contains(declaration.TargetName))
                .Select(declaration => declaration.TargetKind == ModDependencyTargetKind.Assembly
                    && declaration.TargetName is not null
                    && packageAssemblyNames.Contains(declaration.TargetName)
                        ? declaration with { IsBundledInPackage = true }
                        : declaration)
                .ToArray()
        }).ToArray();
    }

    private static IReadOnlyList<ModPluginIdentity> ReadPluginIdentities(
        MetadataReader metadata,
        IReadOnlyList<string> references,
        string assemblyName)
    {
        var plugins = new List<ModPluginIdentity>();
        string? melonId = null;
        string? melonName = null;
        string? melonVersion = null;
        string? melonAuthor = null;
        var melonSources = new List<string>();

        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            var attributeName = GetAttributeTypeName(metadata, attribute.Constructor);
            if (attributeName is null)
                continue;

            var blob = metadata.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1)
                continue;

            if (IsAttribute(attributeName, "BepInPlugin"))
            {
                melonId = blob.ReadSerializedString();
                melonName = blob.ReadSerializedString();
                melonVersion = blob.ReadSerializedString();
                plugins.Add(CreatePlugin(
                    melonId,
                    melonName,
                    null,
                    melonVersion,
                    "BepInPlugin",
                    assemblyName,
                    references));
            }
            else if (IsAttribute(attributeName, "MelonInfo"))
            {
                _ = blob.ReadSerializedString();
                melonName = blob.ReadSerializedString();
                melonVersion = blob.ReadSerializedString();
                melonAuthor = blob.ReadSerializedString();
                _ = blob.ReadSerializedString();
                melonSources.Add("MelonInfo");
            }
            else if (IsAttribute(attributeName, "MelonID"))
            {
                melonId = blob.ReadSerializedString();
                melonSources.Add("MelonID");
            }
        }

        if (melonSources.Count > 0)
        {
            plugins.Add(CreatePlugin(
                melonId,
                melonName,
                melonAuthor,
                melonVersion,
                string.Join(" + ", melonSources.Distinct()),
                assemblyName,
                references));
        }

        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            foreach (var handle in metadata.GetTypeDefinition(typeHandle).GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                var attributeName = GetAttributeTypeName(metadata, attribute.Constructor);
                if (attributeName is null || !IsAttribute(attributeName, "BepInPlugin"))
                    continue;

                var blob = metadata.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() != 1)
                    continue;
                var guid = blob.ReadSerializedString();
                var name = blob.ReadSerializedString();
                var version = blob.ReadSerializedString();
                plugins.Add(CreatePlugin(
                    guid,
                    name,
                    null,
                    version,
                    "BepInPlugin",
                    assemblyName,
                    references));
            }
        }

        return plugins;
    }

    private static ModPluginIdentity CreatePlugin(
        string? originalId,
        string? name,
        string? author,
        string? version,
        string metadataSource,
        string assemblyName,
        IReadOnlyList<string> references) =>
        new()
        {
            OriginalId = originalId,
            Name = name,
            Author = author,
            Version = version,
            AssemblyName = assemblyName,
            MetadataSource = metadataSource,
            Confidence = string.IsNullOrWhiteSpace(originalId)
                ? ModIdentityConfidence.Inferred
                : ModIdentityConfidence.Confirmed,
            AssemblyReferences = references
        };

    private static string? GetAttributeTypeName(MetadataReader metadata, EntityHandle constructor)
    {
        EntityHandle typeHandle = constructor.Kind switch
        {
            HandleKind.MethodDefinition =>
                metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            HandleKind.MemberReference =>
                metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            _ => default
        };
        if (typeHandle.IsNil)
            return null;

        return typeHandle.Kind switch
        {
            HandleKind.TypeReference => GetTypeReferenceName(metadata, (TypeReferenceHandle)typeHandle),
            HandleKind.TypeDefinition => GetTypeDefinitionName(metadata, (TypeDefinitionHandle)typeHandle),
            _ => null
        };
    }

    private static string GetTypeReferenceName(MetadataReader metadata, TypeReferenceHandle handle)
    {
        var type = metadata.GetTypeReference(handle);
        var ns = metadata.GetString(type.Namespace);
        var name = metadata.GetString(type.Name);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private static string GetTypeDefinitionName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        var ns = metadata.GetString(type.Namespace);
        var name = metadata.GetString(type.Name);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private static IEnumerable<string> EnumerateFiles(
        string root,
        ICollection<string> warnings,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > MaximumFilesToInspect)
            {
                warnings.Add($"Analizę ograniczono do {MaximumFilesToInspect} plików.");
                yield break;
            }
            yield return path;
        }
    }

    private static string ResolveEngine(
        string gameEngine,
        string? manifestEngine,
        bool hasUnrealPlugins,
        IReadOnlyList<AssemblyMetadata> assemblies)
    {
        var engine = gameEngine.Trim();
        if (engine.Equals("UE", StringComparison.OrdinalIgnoreCase)
            || engine.Contains("Unreal", StringComparison.OrdinalIgnoreCase))
            return "UE";
        if (engine.Equals("GE", StringComparison.OrdinalIgnoreCase)
            || engine.Contains("Godot", StringComparison.OrdinalIgnoreCase))
            return "GE";
        if (engine.Equals("UN", StringComparison.OrdinalIgnoreCase)
            || engine.Contains("Unity", StringComparison.OrdinalIgnoreCase))
            return "UN";
        if (manifestEngine is not null)
            return manifestEngine;
        if (hasUnrealPlugins)
            return "UE";
        if (assemblies.Any(item => item.Loader is not null))
            return "UN";
        return "Unknown";
    }

    private static bool IsUnityEngine(string gameEngine) =>
        gameEngine.Equals("UN", StringComparison.OrdinalIgnoreCase)
        || gameEngine.Contains("Unity", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveLoader(IEnumerable<string?> values)
    {
        var loaders = values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return loaders.Length == 1 ? loaders[0] : null;
    }

    private static string? ResolveSingle(IEnumerable<string?> values)
    {
        var distinct = values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return distinct.Length == 1 ? distinct[0] : null;
    }

    private static string? ResolveLoader(IReadOnlyList<string> references)
    {
        if (references.Any(reference => reference.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase)))
            return "BepInEx";
        if (references.Any(reference => reference.StartsWith("MelonLoader", StringComparison.OrdinalIgnoreCase)))
            return "MelonLoader";
        return null;
    }

    private static string? ResolveRuntime(IReadOnlyList<string> references)
    {
        var isIl2Cpp = references.Any(reference =>
            reference.StartsWith("Il2CppInterop.", StringComparison.OrdinalIgnoreCase)
            || reference.Equals("UnhollowerBaseLib", StringComparison.OrdinalIgnoreCase)
            || reference.Contains("BepInEx.Unity.IL2CPP", StringComparison.OrdinalIgnoreCase));
        if (isIl2Cpp)
            return "IL2CPP";
        if (references.Any(reference => reference.Contains("BepInEx.Unity.Mono", StringComparison.OrdinalIgnoreCase)))
            return "Mono";
        return null;
    }

    private static string? ReadRuntime(JsonElement element)
    {
        foreach (var property in new[] { "runtime", "unityRuntime", "unity_runtime", "scriptingBackend", "scripting_backend" })
        {
            var value = ReadString(element, property);
            if (value is not null
                && (value.Equals("Mono", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("IL2CPP", StringComparison.OrdinalIgnoreCase)))
                return value;
        }
        return null;
    }

    private static IReadOnlyList<string> ReadSupportedGames(JsonElement element)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "game", "gameId", "game_id", "gameName", "game_name", "supportedGame", "supported_game" })
        {
            var value = ReadString(element, name);
            if (value is not null)
                result.Add(value);
        }

        foreach (var name in new[] { "games", "supportedGames", "supported_games" })
        {
            if (!TryGetProperty(element, name, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                result.Add(value.GetString()!.Trim());
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(item.GetString()))
                        result.Add(item.GetString()!.Trim());
                }
            }
        }
        return result.ToArray();
    }

    private static string? ReadLoader(JsonElement element)
    {
        foreach (var property in new[] { "loader", "modLoader", "mod_loader", "requiredLoader", "required_loader" })
        {
            var value = ReadString(element, property);
            if (value is not null
                && (value.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
                    || value.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase)))
                return value.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
                    ? "BepInEx"
                    : "MelonLoader";
        }
        return null;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool IsAttribute(string fullName, string shortName) =>
        fullName.EndsWith(shortName, StringComparison.Ordinal)
        || fullName.EndsWith(shortName + "Attribute", StringComparison.Ordinal);

    private static string? ReadNumberAsString(JsonElement element, string propertyName) =>
        TryGetProperty(element, propertyName, out var value)
        && value.ValueKind == JsonValueKind.Number
            ? value.GetRawText()
            : null;

    private static async Task<string> CalculateSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
