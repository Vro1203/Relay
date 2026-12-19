using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;

namespace Relay.Infrastructure.Storage;

internal static partial class ModDependencyAnalyzer
{
    private const int MaximumManifestBytes = 256 * 1024;
    private const int MaximumManifestCount = 128;
    private const int MaximumFilesToInspect = 512;

    private sealed record ManifestSource(
        string RelativePath,
        string? Content,
        string? Error,
        bool IsExternal);

    private sealed class AnalysisState
    {
        public List<ModDependencyDeclaration> Declarations { get; } = [];
        public List<string> Diagnostics { get; } = [];
        public int ManifestCount { get; set; }
        public int AssemblyCount { get; set; }
        public int ParsedManifestCount { get; set; }
        public int FailedManifestCount { get; set; }
    }

    private readonly record struct DependencyKey(
        ModDependencyKind Kind,
        ModDependencyTargetKind TargetKind,
        string? DeclaringModId,
        string? DeclaringPackageId,
        string? TargetModId,
        string? TargetPackageId,
        string? TargetName,
        string? TargetValue,
        string? TargetVersion,
        string? VersionRequirement,
        ModDependencyVersionConstraintKind VersionConstraintKind,
        bool TargetMustLoadBefore);

    public static async Task<ModDependencyAnalysis> AnalyzeAsync(
        string gameEngine,
        string archivePath,
        string extractedDirectory,
        string? extraManifestPath,
        CancellationToken cancellationToken)
    {
        var state = new AnalysisState();
        var isGodotGame = IsGodotEngine(gameEngine);
        var sources = await ReadManifestSourcesAsync(
            archivePath,
            extractedDirectory,
            extraManifestPath,
            state.Diagnostics,
            cancellationToken);

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Content is null)
            {
                if (isGodotGame || IsNestedGodotManifest(source.RelativePath) || source.IsExternal)
                {
                    state.ManifestCount++;
                    state.FailedManifestCount++;
                    state.Diagnostics.Add(source.Error ?? $"Nie można odczytać manifestu {source.RelativePath}.");
                }
                continue;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(source.Content);
            }
            catch (JsonException exception)
            {
                if (isGodotGame || IsNestedGodotManifest(source.RelativePath) || source.IsExternal)
                {
                    state.ManifestCount++;
                    state.FailedManifestCount++;
                    state.Diagnostics.Add($"Uszkodzony manifest {source.RelativePath}: {exception.Message}");
                }
                continue;
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    if (isGodotGame || IsNestedGodotManifest(source.RelativePath) || source.IsExternal)
                    {
                        state.ManifestCount++;
                        state.FailedManifestCount++;
                        state.Diagnostics.Add($"Manifest {source.RelativePath} nie zawiera obiektu JSON.");
                    }
                    continue;
                }

                var root = document.RootElement;
                if (!isGodotGame
                    && !IsNestedGodotManifest(source.RelativePath)
                    && !LooksLikeGodotManifest(root)
                    && !LooksLikeThunderstoreManifest(root))
                {
                    continue;
                }

                state.ManifestCount++;
                var failedBefore = state.Diagnostics.Count;
                ParseManifest(root, source.RelativePath, state, cancellationToken);
                if (state.Diagnostics.Count == failedBefore)
                    state.ParsedManifestCount++;
                else
                    state.FailedManifestCount++;
            }
        }

        MarkDuplicatesAndConflicts(state);
        if (state.ManifestCount == 0)
        {
            var status = isGodotGame
                ? (state.Diagnostics.Count == 0
                    ? ModDependencyAnalysisStatus.ManifestNotFound
                    : ModDependencyAnalysisStatus.AnalysisFailed)
                : ModDependencyAnalysisStatus.Unknown;
            if (status == ModDependencyAnalysisStatus.ManifestNotFound)
                state.Diagnostics.Add("Nie znaleziono manifestu Godot; brak wpisów nie oznacza braku zależności.");
            else if (status == ModDependencyAnalysisStatus.Unknown)
                state.Diagnostics.Add("Nie znaleziono obsługiwanych metadanych zależności; ich brak nie oznacza braku zależności.");
            return ToResult(state, status);
        }

        var finalStatus = state.ParsedManifestCount == 0
            ? ModDependencyAnalysisStatus.AnalysisFailed
            : state.FailedManifestCount > 0
                ? ModDependencyAnalysisStatus.Partial
                : state.Diagnostics.Count > 0
                    ? ModDependencyAnalysisStatus.Ambiguous
                    : state.Declarations.Count == 0
                        ? ModDependencyAnalysisStatus.NoDependencies
                        : ModDependencyAnalysisStatus.Succeeded;
        return ToResult(state, finalStatus);
    }

    private static async Task<IReadOnlyList<ManifestSource>> ReadManifestSourcesAsync(
        string archivePath,
        string extractedDirectory,
        string? extraManifestPath,
        ICollection<string> diagnostics,
        CancellationToken cancellationToken)
    {
        var sources = new Dictionary<string, ManifestSource>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(extractedDirectory))
        {
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                var paths = (File.GetAttributes(extractedDirectory) & FileAttributes.ReparsePoint) != 0
                    ? Array.Empty<string>()
                    : Directory.EnumerateFiles(extractedDirectory, "manifest.json", options)
                        .Take(MaximumFilesToInspect + 1)
                        .ToArray();
                if (paths.Length > MaximumFilesToInspect)
                    diagnostics.Add($"Analizę manifestów ograniczono do {MaximumFilesToInspect} plików.");

                foreach (var path in paths.Take(MaximumFilesToInspect))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    var relative = NormalizeRelativePath(Path.GetRelativePath(extractedDirectory, path));
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.Length > MaximumManifestBytes)
                        {
                            sources[relative] = new ManifestSource(
                                relative,
                                null,
                                $"Manifest {relative} przekracza limit rozmiaru.",
                                false);
                            continue;
                        }

                        sources[relative] = new ManifestSource(
                            relative,
                            await File.ReadAllTextAsync(path, cancellationToken),
                            null,
                            false);
                    }
                    catch (Exception exception) when (
                        exception is IOException or UnauthorizedAccessException)
                    {
                        sources[relative] = new ManifestSource(
                            relative,
                            null,
                            $"Nie można odczytać manifestu {relative}: {exception.Message}",
                            false);
                    }
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                diagnostics.Add($"Nie można przeszukać katalogu modów: {exception.Message}");
            }
        }

        var archiveExtension = Path.GetExtension(archivePath);
        if (archiveExtension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || archiveExtension.Equals(".rar", StringComparison.OrdinalIgnoreCase)
            || archiveExtension.Equals(".7z", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using IArchive archive = archiveExtension.ToLowerInvariant() switch
                {
                    ".rar" => RarArchive.OpenArchive(archivePath),
                    ".7z" => SevenZipArchive.OpenArchive(archivePath),
                    _ => ZipArchive.OpenArchive(archivePath)
                };
                var manifestEntries = archive.Entries
                    .Where(entry => !entry.IsDirectory
                        && entry.Key is not null
                        && Path.GetFileName(entry.Key.Replace('\\', '/'))
                            .Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                    .Take(MaximumManifestCount + 1)
                    .ToArray();
                if (manifestEntries.Length > MaximumManifestCount)
                    diagnostics.Add($"Analizę manifestów archiwum ograniczono do {MaximumManifestCount} plików.");

                foreach (var entry in manifestEntries.Take(MaximumManifestCount))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = NormalizeRelativePath(entry.Key!);
                    if (sources.ContainsKey(relative))
                        continue;

                    if (entry.Size > MaximumManifestBytes)
                    {
                        sources[relative] = new ManifestSource(
                            relative,
                            null,
                            $"Manifest {relative} przekracza limit rozmiaru.",
                            false);
                        continue;
                    }

                    try
                    {
                        using var stream = entry.OpenEntryStream();
                        sources[relative] = new ManifestSource(
                            relative,
                            ReadBoundedText(stream),
                            null,
                            false);
                    }
                    catch (Exception exception) when (
                        exception is InvalidDataException or IOException or ArchiveException)
                    {
                        sources[relative] = new ManifestSource(
                            relative,
                            null,
                            $"Nie można odczytać manifestu {relative}: {exception.Message}",
                            false);
                    }
                }
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or ArchiveException
                    or ArgumentException)
            {
                diagnostics.Add($"Nie można odczytać archiwum podczas analizy zależności: {exception.Message}");
            }
        }

        if (sources.Count == 0 && !string.IsNullOrWhiteSpace(extraManifestPath)
            && File.Exists(extraManifestPath))
        {
            try
            {
                var info = new FileInfo(extraManifestPath);
                if (info.Length > MaximumManifestBytes)
                {
                    sources["manifest.json"] = new ManifestSource(
                        "manifest.json",
                        null,
                        "Manifest przekracza limit rozmiaru.",
                        true);
                }
                else
                {
                    sources["manifest.json"] = new ManifestSource(
                        "manifest.json",
                        await File.ReadAllTextAsync(extraManifestPath, cancellationToken),
                        null,
                        true);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                sources["manifest.json"] = new ManifestSource(
                    "manifest.json",
                    null,
                    $"Nie można odczytać manifestu: {exception.Message}",
                    true);
            }
        }

        return sources.Values.ToArray();
    }

    private static void ParseManifest(
        JsonElement root,
        string manifestPath,
        AnalysisState state,
        CancellationToken cancellationToken)
    {
        var namespaceName = ReadString(root, "namespace");
        var modName = ReadString(root, "name");
        var isThunderstorePackageManifest = !IsNestedGodotManifest(manifestPath)
            && LooksLikeThunderstoreManifest(root);
        var declaringModId = !isThunderstorePackageManifest
            && !string.IsNullOrWhiteSpace(namespaceName)
            && !string.IsNullOrWhiteSpace(modName)
                ? $"{namespaceName}-{modName}"
                : null;
        var declaringPackageId = isThunderstorePackageManifest
            ? !string.IsNullOrWhiteSpace(namespaceName) && !string.IsNullOrWhiteSpace(modName)
                ? $"{namespaceName}-{modName}"
                : modName?.Contains('-', StringComparison.Ordinal) == true
                    ? modName
                    : null
            : null;

        AddProperty(root, "dependencies", ModDependencyKind.Required, manifestPath,
            declaringModId, declaringPackageId, isThunderstorePackageManifest, state, cancellationToken);

        var extra = TryGetProperty(root, "extra", out var extraValue)
            && extraValue.ValueKind == JsonValueKind.Object
                ? extraValue
                : default;
        if (TryGetProperty(root, "extra", out extraValue)
            && extraValue.ValueKind != JsonValueKind.Object)
        {
            state.Diagnostics.Add($"Manifest {manifestPath}: pole extra ma nieobsługiwany format.");
        }

        var godotExtra = TryGetProperty(extra, "godot", out var godotValue)
            && godotValue.ValueKind == JsonValueKind.Object
                ? godotValue
                : default;
        if (TryGetProperty(extra, "godot", out godotValue)
            && godotValue.ValueKind != JsonValueKind.Object)
        {
            state.Diagnostics.Add($"Manifest {manifestPath}: pole extra.godot ma nieobsługiwany format.");
        }

        AddPropertyAtBothLevels(root, godotExtra, "optional_dependencies", "optionalDependencies",
            ModDependencyKind.Optional, manifestPath, declaringModId, declaringPackageId, state, cancellationToken);
        AddPropertyAtBothLevels(root, godotExtra, "load_before", "loadBefore",
            ModDependencyKind.LoadBefore, manifestPath, declaringModId, declaringPackageId, state, cancellationToken);
        AddPropertyAtBothLevels(root, godotExtra, "incompatibilities", "incompatibility",
            ModDependencyKind.Incompatible, manifestPath, declaringModId, declaringPackageId, state, cancellationToken);
        AddPropertyAtBothLevels(root, godotExtra, "compatible_game_version", "compatibleGameVersion",
            ModDependencyKind.GameVersion, manifestPath, declaringModId, declaringPackageId, state, cancellationToken);
        AddPropertyAtBothLevels(root, godotExtra, "compatible_mod_loader_version", "compatibleModLoaderVersion",
            ModDependencyKind.LoaderVersion, manifestPath, declaringModId, declaringPackageId, state, cancellationToken);
    }

    private static void AddPropertyAtBothLevels(
        JsonElement root,
        JsonElement godotExtra,
        string snakeCaseName,
        string alternateName,
        ModDependencyKind kind,
        string manifestPath,
        string? declaringModId,
        string? declaringPackageId,
        AnalysisState state,
        CancellationToken cancellationToken)
    {
        AddProperty(root, snakeCaseName, kind, manifestPath, declaringModId, declaringPackageId,
            false, state, cancellationToken);
        AddProperty(root, alternateName, kind, manifestPath, declaringModId, declaringPackageId,
            false, state, cancellationToken);
        AddProperty(godotExtra, snakeCaseName, kind, manifestPath, declaringModId, declaringPackageId,
            false, state, cancellationToken);
        AddProperty(godotExtra, alternateName, kind, manifestPath, declaringModId, declaringPackageId,
            false, state, cancellationToken);
    }

    private static void AddProperty(
        JsonElement parent,
        string propertyName,
        ModDependencyKind kind,
        string manifestPath,
        string? declaringModId,
        string? declaringPackageId,
        bool isThunderstorePackageManifest,
        AnalysisState state,
        CancellationToken cancellationToken)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !TryGetProperty(parent, propertyName, out var value))
            return;

        AddValue(value, kind, manifestPath + "#/" + propertyName,
            declaringModId, declaringPackageId, isThunderstorePackageManifest, state, cancellationToken);
    }

    private static void AddValue(
        JsonElement value,
        ModDependencyKind kind,
        string source,
        string? declaringModId,
        string? declaringPackageId,
        bool isThunderstorePackageManifest,
        AnalysisState state,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                AddStringDeclaration(
                    value.GetString()!,
                    kind,
                    source,
                    declaringModId,
                    declaringPackageId,
                    isThunderstorePackageManifest,
                    state);
                return;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    AddValue(item, kind, $"{source}/{index}", declaringModId, declaringPackageId,
                        isThunderstorePackageManifest, state, cancellationToken);
                    index++;
                }
                return;
            case JsonValueKind.Object when kind == ModDependencyKind.Required:
                AddObjectDependencies(value, source, declaringModId, declaringPackageId, state);
                return;
            case JsonValueKind.Object:
                state.Diagnostics.Add($"Deklaracja {source} używa nieobsługiwanego obiektu JSON.");
                state.Declarations.Add(new ModDependencyDeclaration
                {
                    Kind = kind,
                    RawDeclaration = value.GetRawText(),
                    DeclaringModId = declaringModId,
                    DeclaringPackageId = declaringPackageId,
                    Source = source,
                    Confidence = ModIdentityConfidence.Unknown
                });
                return;
            default:
                state.Diagnostics.Add($"Deklaracja {source} nie jest tekstem ani listą deklaracji.");
                state.Declarations.Add(new ModDependencyDeclaration
                {
                    Kind = kind,
                    RawDeclaration = value.GetRawText(),
                    DeclaringModId = declaringModId,
                    DeclaringPackageId = declaringPackageId,
                    Source = source,
                    Confidence = ModIdentityConfidence.Unknown
                });
                return;
        }
    }

    private static void AddObjectDependencies(
        JsonElement value,
        string source,
        string? declaringModId,
        string? declaringPackageId,
        AnalysisState state)
    {
        var isPackageId = TryGetProperty(value, "package_id", out var idValue);
        string? targetId = null;
        if (isPackageId || TryGetProperty(value, "id", out idValue)
            || TryGetProperty(value, "mod_id", out idValue))
        {
            if (idValue.ValueKind == JsonValueKind.String)
                targetId = idValue.GetString();
        }
        else
        {
            var namespaceName = ReadString(value, "namespace");
            var name = ReadString(value, "name");
            if (namespaceName is not null && name is not null)
                targetId = $"{namespaceName}-{name}";
        }

        if (targetId is not null)
        {
            var version = ReadString(value, "version") ?? ReadString(value, "version_number");
            state.Declarations.Add(new ModDependencyDeclaration
            {
                Kind = ModDependencyKind.Required,
                RawDeclaration = value.GetRawText(),
                DeclaringModId = declaringModId,
                DeclaringPackageId = declaringPackageId,
                TargetKind = isPackageId ? ModDependencyTargetKind.Package : ModDependencyTargetKind.Mod,
                TargetModId = isPackageId ? null : targetId,
                TargetPackageId = isPackageId ? targetId : null,
                TargetVersion = version,
                Source = source,
                Confidence = ModIdentityConfidence.Confirmed
            });
            return;
        }

        foreach (var property in value.EnumerateObject())
        {
            var versionRequirement = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()
                : null;
            state.Declarations.Add(new ModDependencyDeclaration
            {
                Kind = ModDependencyKind.Required,
                RawDeclaration = property.Value.GetRawText(),
                DeclaringModId = declaringModId,
                DeclaringPackageId = declaringPackageId,
                TargetModId = property.Name,
                VersionRequirement = versionRequirement,
                Source = source + "/" + EscapeJsonPointer(property.Name),
                Confidence = ModIdentityConfidence.Confirmed
            });
        }
    }

    private static void AddStringDeclaration(
        string raw,
        ModDependencyKind kind,
        string source,
        string? declaringModId,
        string? declaringPackageId,
        bool isThunderstorePackageManifest,
        AnalysisState state)
    {
        if (kind is ModDependencyKind.GameVersion or ModDependencyKind.LoaderVersion)
        {
            state.Declarations.Add(new ModDependencyDeclaration
            {
                Kind = kind,
                RawDeclaration = raw,
                DeclaringModId = declaringModId,
                DeclaringPackageId = declaringPackageId,
                TargetKind = kind == ModDependencyKind.GameVersion
                    ? ModDependencyTargetKind.Game
                    : ModDependencyTargetKind.Loader,
                VersionRequirement = raw,
                Source = source,
                Confidence = string.IsNullOrWhiteSpace(raw)
                    ? ModIdentityConfidence.Unknown
                    : ModIdentityConfidence.Confirmed
            });
            return;
        }

        if (kind == ModDependencyKind.Required
            && isThunderstorePackageManifest
            && TryParseThunderstoreDependency(raw, out var parsed))
        {
            state.Declarations.Add(new ModDependencyDeclaration
            {
                Kind = kind,
                RawDeclaration = raw,
                DeclaringModId = declaringModId,
                DeclaringPackageId = declaringPackageId,
                TargetKind = ModDependencyTargetKind.Package,
                TargetPackageId = parsed.PackageId,
                TargetNamespace = parsed.Namespace,
                TargetName = parsed.Name,
                TargetVersion = parsed.Version,
                Source = source,
                Confidence = ModIdentityConfidence.Confirmed,
                IsSelfReference = declaringPackageId is not null
                    && declaringPackageId.Equals(parsed.PackageId, StringComparison.OrdinalIgnoreCase)
            });
            return;
        }

        var target = raw.Trim();
        var confidenceForId = string.IsNullOrWhiteSpace(target)
            ? ModIdentityConfidence.Unknown
            : ModIdentityConfidence.Confirmed;
        state.Declarations.Add(new ModDependencyDeclaration
        {
            Kind = kind,
            RawDeclaration = raw,
            DeclaringModId = declaringModId,
            DeclaringPackageId = declaringPackageId,
            TargetModId = string.IsNullOrWhiteSpace(target) ? null : target,
            Source = source,
            Confidence = confidenceForId,
            IsSelfReference = declaringModId is not null
                && declaringModId.Equals(target, StringComparison.OrdinalIgnoreCase)
        });
    }

    private static void MarkDuplicatesAndConflicts(AnalysisState state)
    {
        var duplicateGroups = state.Declarations
            .Select((declaration, index) => (declaration, index))
            .GroupBy(item => new DependencyKey(
                item.declaration.Kind,
                item.declaration.TargetKind,
                item.declaration.DeclaringModId,
                item.declaration.DeclaringPackageId,
                item.declaration.TargetModId,
                item.declaration.TargetPackageId,
                item.declaration.TargetName,
                item.declaration.TargetValue,
                item.declaration.TargetVersion,
                item.declaration.VersionRequirement,
                item.declaration.VersionConstraintKind,
                item.declaration.TargetMustLoadBefore),
                DependencyKeyComparer.Instance)
            .Where(group => group.Count() > 1)
            .ToArray();
        foreach (var group in duplicateGroups)
        {
            foreach (var item in group)
                state.Declarations[item.index] = item.declaration with { IsDuplicate = true };
            state.Diagnostics.Add($"Powtórzona deklaracja zależności: {group.First().declaration.RawDeclaration}.");
        }

        foreach (var declaration in state.Declarations.Where(item => item.IsSelfReference))
            state.Diagnostics.Add($"Mod deklaruje zależność od samego siebie: {declaration.RawDeclaration}.");

        var relationKinds = new HashSet<ModDependencyKind>
        {
            ModDependencyKind.Required,
            ModDependencyKind.Optional,
            ModDependencyKind.LoadBefore,
            ModDependencyKind.LoadAfter,
            ModDependencyKind.Incompatible
        };
        var targetGroups = state.Declarations
            .Where(item => relationKinds.Contains(item.Kind)
                && (item.TargetModId is not null
                    || item.TargetPackageId is not null
                    || item.TargetName is not null))
            .GroupBy(item => (
                item.DeclaringModId,
                item.DeclaringPackageId,
                item.TargetKind,
                Target: item.TargetModId ?? item.TargetPackageId ?? item.TargetName),
                DependencyTargetComparer.Instance);
        foreach (var group in targetGroups)
        {
            var kinds = group.Select(item => item.Kind).Distinct().ToArray();
            if (kinds.Length > 1)
                state.Diagnostics.Add($"Sprzeczne typy zależności dla celu {group.Key.Target}.");

            var requirements = group.Select(item => item.VersionRequirement ?? item.TargetVersion)
                .Where(requirement => requirement is not null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (requirements.Length > 1)
                state.Diagnostics.Add($"Sprzeczne wymagania wersji dla celu {group.Key.Target}.");
        }
    }

    private static ModDependencyAnalysis ToResult(
        AnalysisState state,
        ModDependencyAnalysisStatus status) =>
        new()
        {
            Status = status,
            ManifestCount = state.ManifestCount,
            AssemblyCount = state.AssemblyCount,
            Declarations = state.Declarations,
            Diagnostics = state.Diagnostics.Distinct(StringComparer.Ordinal).ToArray()
        };

    internal static ModDependencyAnalysis MergeUnityAnalysis(
        ModDependencyAnalysis manifestAnalysis,
        IEnumerable<ModDependencyDeclaration> assemblyDeclarations,
        IEnumerable<string> assemblyDiagnostics,
        int recognizedAssemblyCount)
    {
        var assemblyIssues = assemblyDiagnostics.ToArray();
        var state = new AnalysisState
        {
            ManifestCount = manifestAnalysis.ManifestCount,
            AssemblyCount = manifestAnalysis.AssemblyCount + recognizedAssemblyCount
        };
        state.Declarations.AddRange(manifestAnalysis.Declarations);
        state.Declarations.AddRange(assemblyDeclarations);
        state.Diagnostics.AddRange(manifestAnalysis.Diagnostics);
        state.Diagnostics.AddRange(assemblyIssues);
        var initialDiagnosticCount = state.Diagnostics.Count;
        MarkDuplicatesAndConflicts(state);

        var hasSourceFailure = assemblyIssues.Length > 0
            || manifestAnalysis.Status is ModDependencyAnalysisStatus.Failed
                or ModDependencyAnalysisStatus.AnalysisFailed
                or ModDependencyAnalysisStatus.Partial;
        var hasAmbiguity = manifestAnalysis.Status == ModDependencyAnalysisStatus.Ambiguous
            || state.Diagnostics.Count > initialDiagnosticCount;
        var hasManifestAnalysis = manifestAnalysis.Status is ModDependencyAnalysisStatus.Succeeded
            or ModDependencyAnalysisStatus.NoDependencies
            or ModDependencyAnalysisStatus.Ambiguous
            or ModDependencyAnalysisStatus.Partial;

        ModDependencyAnalysisStatus status;
        if (hasSourceFailure)
        {
            status = recognizedAssemblyCount > 0 || hasManifestAnalysis
                ? ModDependencyAnalysisStatus.Partial
                : manifestAnalysis.Status == ModDependencyAnalysisStatus.AnalysisFailed
                    ? ModDependencyAnalysisStatus.AnalysisFailed
                    : ModDependencyAnalysisStatus.Failed;
        }
        else if (recognizedAssemblyCount > 0 && manifestAnalysis.Status == ModDependencyAnalysisStatus.ManifestNotFound)
        {
            status = ModDependencyAnalysisStatus.Partial;
        }
        else if (hasAmbiguity)
        {
            status = ModDependencyAnalysisStatus.Ambiguous;
        }
        else if (recognizedAssemblyCount > 0 || hasManifestAnalysis)
        {
            status = state.Declarations.Count == 0
                ? ModDependencyAnalysisStatus.NoDependencies
                : ModDependencyAnalysisStatus.Succeeded;
        }
        else
        {
            status = manifestAnalysis.Status;
        }

        return ToResult(state, status);
    }

    private static bool LooksLikeGodotManifest(JsonElement root)
    {
        if (!LooksLikeThunderstoreManifest(root)
            && TryGetProperty(root, "namespace", out _)
            && TryGetProperty(root, "name", out _))
            return true;
        return TryGetProperty(root, "extra", out var extra)
            && extra.ValueKind == JsonValueKind.Object
            && TryGetProperty(extra, "godot", out var godot)
            && godot.ValueKind == JsonValueKind.Object;
    }

    private static bool LooksLikeThunderstoreManifest(JsonElement root)
    {
        var name = ReadString(root, "name");
        if (ReadString(root, "version_number") is null
            || name is null)
            return false;

        return (TryGetProperty(root, "dependencies", out _)
                || TryGetProperty(root, "website_url", out _)
                || TryGetProperty(root, "websiteUrl", out _));
    }

    private static bool IsGodotEngine(string value) =>
        value.Equals("GE", StringComparison.OrdinalIgnoreCase)
        || value.Contains("Godot", StringComparison.OrdinalIgnoreCase);

    private static bool IsNestedGodotManifest(string path) =>
        NormalizeRelativePath(path)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.Equals("mods-unpacked", StringComparison.OrdinalIgnoreCase));

    private static bool TryParseThunderstoreDependency(string raw, out ThunderstoreDependency parsed)
    {
        parsed = default;
        var lastSeparator = raw.LastIndexOf('-');
        if (lastSeparator <= 0 || lastSeparator == raw.Length - 1)
            return false;

        var version = raw[(lastSeparator + 1)..];
        if (!ThunderstoreVersionPattern().IsMatch(version))
            return false;

        var packageId = raw[..lastSeparator];
        var namespaceSeparator = packageId.IndexOf('-');
        if (namespaceSeparator <= 0 || namespaceSeparator == packageId.Length - 1)
            return false;

        parsed = new ThunderstoreDependency(
            packageId,
            packageId[..namespaceSeparator],
            packageId[(namespaceSeparator + 1)..],
            version);
        return true;
    }

    private static string ReadBoundedText(Stream stream)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[81920];
        int read;
        while ((read = stream.Read(bytes, 0, bytes.Length)) > 0)
        {
            if (buffer.Length + read > MaximumManifestBytes)
                throw new InvalidDataException("Manifest przekracza limit rozmiaru.");
            buffer.Write(bytes, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private static string EscapeJsonPointer(string value) =>
        value.Replace("~", "~0", StringComparison.Ordinal)
            .Replace("/", "~1", StringComparison.Ordinal);

    private static string? ReadString(JsonElement element, string propertyName) =>
        TryGetProperty(element, propertyName, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() is { Length: > 0 } text ? text : null
            : null;

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private readonly record struct ThunderstoreDependency(
        string PackageId,
        string Namespace,
        string Name,
        string Version);

    private sealed class DependencyKeyComparer : IEqualityComparer<DependencyKey>
    {
        public static DependencyKeyComparer Instance { get; } = new();

        public bool Equals(DependencyKey x, DependencyKey y) =>
            x.Kind == y.Kind
            && x.TargetKind == y.TargetKind
            && StringComparer.OrdinalIgnoreCase.Equals(x.DeclaringModId, y.DeclaringModId)
            && StringComparer.OrdinalIgnoreCase.Equals(x.DeclaringPackageId, y.DeclaringPackageId)
            && StringComparer.OrdinalIgnoreCase.Equals(x.TargetModId, y.TargetModId)
            && StringComparer.OrdinalIgnoreCase.Equals(x.TargetPackageId, y.TargetPackageId)
            && StringComparer.OrdinalIgnoreCase.Equals(x.TargetName, y.TargetName)
            && StringComparer.OrdinalIgnoreCase.Equals(x.TargetValue, y.TargetValue)
            && StringComparer.OrdinalIgnoreCase.Equals(x.TargetVersion, y.TargetVersion)
            && StringComparer.OrdinalIgnoreCase.Equals(x.VersionRequirement, y.VersionRequirement)
            && x.VersionConstraintKind == y.VersionConstraintKind
            && x.TargetMustLoadBefore == y.TargetMustLoadBefore;

        public int GetHashCode(DependencyKey value)
        {
            var hash = new HashCode();
            hash.Add(value.Kind);
            hash.Add(value.TargetKind);
            hash.Add(value.DeclaringModId, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.DeclaringPackageId, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.TargetModId, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.TargetPackageId, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.TargetName, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.TargetValue, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.TargetVersion, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.VersionRequirement, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.VersionConstraintKind);
            hash.Add(value.TargetMustLoadBefore);
            return hash.ToHashCode();
        }
    }

    private sealed class DependencyTargetComparer : IEqualityComparer<(
        string? DeclaringModId,
        string? DeclaringPackageId,
        ModDependencyTargetKind TargetKind,
        string? Target)>
    {
        public static DependencyTargetComparer Instance { get; } = new();

        public bool Equals(
            (string? DeclaringModId, string? DeclaringPackageId, ModDependencyTargetKind TargetKind, string? Target) x,
            (string? DeclaringModId, string? DeclaringPackageId, ModDependencyTargetKind TargetKind, string? Target) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.DeclaringModId, y.DeclaringModId)
            && StringComparer.OrdinalIgnoreCase.Equals(x.DeclaringPackageId, y.DeclaringPackageId)
            && x.TargetKind == y.TargetKind
            && StringComparer.OrdinalIgnoreCase.Equals(x.Target, y.Target);

        public int GetHashCode((
            string? DeclaringModId,
            string? DeclaringPackageId,
            ModDependencyTargetKind TargetKind,
            string? Target) value)
        {
            var hash = new HashCode();
            hash.Add(value.DeclaringModId, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.DeclaringPackageId, StringComparer.OrdinalIgnoreCase);
            hash.Add(value.TargetKind);
            hash.Add(value.Target, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }

    [GeneratedRegex(@"^[vV]?\d+(?:\.\d+){1,3}(?:[-+][0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ThunderstoreVersionPattern();
}
