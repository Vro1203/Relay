using System.Security.Cryptography;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.Connect;

internal sealed record StagedFileConflict(Guid OtherModId, string DestinationPath);

internal sealed record StagedFileConflictResult(
    IReadOnlyList<StagedFileConflict> Conflicts,
    IReadOnlyList<Guid> VerifiedModIds,
    IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<ModDeploymentFile>? RegistrySnapshot { get; init; }
    public IReadOnlyList<Guid> VerifiedDeploymentIds { get; init; } = [];
    public string? UnrealTargetDirectory { get; init; }

    public IReadOnlyList<StagedFileConflict> ForActiveMods(
        Guid updatedModId,
        IReadOnlyList<Mod> plannedMods,
        IReadOnlySet<Guid> uncertainModIds)
    {
        var active = plannedMods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .Select(mod => mod.Id)
            .ToHashSet();
        return active.Contains(updatedModId) && !uncertainModIds.Contains(updatedModId)
            ? Conflicts.Where(conflict => active.Contains(conflict.OtherModId)
                && !uncertainModIds.Contains(conflict.OtherModId)).ToArray()
            : [];
    }
}

internal static class StagedFileConflictCheck
{
    private sealed record FilePlan(IReadOnlyDictionary<string, string> Files, string? UnrealTargetDirectory = null);

    private const int MaximumWorkFiles = 10000;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static async Task<StagedFileConflictResult> EvaluateAsync(
        IAppDataPaths paths,
        Game game,
        Mod existingMod,
        Mod updatedMod,
        string stagedWorkDirectory,
        IReadOnlyList<Mod> relevantMods,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var verified = new List<Guid>();
        var verifiedDeployments = new List<Guid>();
        var conflicts = new List<StagedFileConflict>();
        if (existingMod.GameId != game.Id
            || updatedMod.GameId != game.Id
            || existingMod.Id != updatedMod.Id
            || relevantMods.Any(mod => mod.GameId != game.Id))
            throw new ArgumentException("Plan konfliktów może dotyczyć tylko modów jednej gry.");

        var staged = await ReadPlanAsync(
            paths, game, updatedMod, stagedWorkDirectory, cancellationToken);
        if (staged is null)
        {
            warnings.Add("WALKI nie może wyznaczyć pełnego planu plików nowej wersji dla tego typu moda.");
            return new StagedFileConflictResult(conflicts, verified, warnings);
        }

        if (!await ModIdentityAnalyzer.IsContentCurrentAsync(existingMod, cancellationToken))
        {
            warnings.Add($"Nie można potwierdzić poprzedniej zawartości moda „{existingMod.Name}” dla porównania konfliktów.");
            return new StagedFileConflictResult(conflicts, verified, warnings);
        }
        verified.Add(existingMod.Id);
        var registry = existingMod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
            || relevantMods.Any(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                ? await ModLibraryService.LoadRegistryByGameAsync(paths, game.Id, cancellationToken)
                : [];
        var oldWork = ModLibraryService.GetWorkDirectory(existingMod.ArchivePath!, false);
        var previous = await ReadPlanAsync(paths, game, existingMod, oldWork, cancellationToken);
        if (previous is not null && existingMod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
        {
            var deployed = await ReadVerifiedDeploymentPlanAsync(
                game, existingMod, oldWork, previous.Files.Values, registry, cancellationToken);
            previous = deployed is null ? null : previous with { Files = deployed };
            if (deployed is not null)
                verifiedDeployments.Add(existingMod.Id);
        }
        if (previous is null)
        {
            warnings.Add($"Nie można potwierdzić poprzedniego planu plików lub wdrożenia moda „{existingMod.Name}”.");
            return new StagedFileConflictResult(conflicts, verified, warnings);
        }

        foreach (var other in relevantMods.Where(mod => mod.Id != existingMod.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await ModIdentityAnalyzer.IsContentCurrentAsync(other, cancellationToken))
            {
                warnings.Add($"Nie można potwierdzić zawartości moda „{other.Name}” dla porównania konfliktów.");
                continue;
            }
            verified.Add(other.Id);
            var otherWork = ModLibraryService.GetWorkDirectory(other.ArchivePath!, false);
            var otherPlan = await ReadPlanAsync(paths, game, other, otherWork, cancellationToken);
            if (otherPlan is not null && other.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            {
                var deployed = await ReadVerifiedDeploymentPlanAsync(
                    game, other, otherWork, otherPlan.Files.Values, registry, cancellationToken);
                otherPlan = deployed is null ? null : otherPlan with { Files = deployed };
                if (deployed is not null)
                    verifiedDeployments.Add(other.Id);
            }
            if (otherPlan is null)
            {
                warnings.Add($"Nie można potwierdzić planu plików lub wdrożenia moda „{other.Name}” dla porównania konfliktów.");
                continue;
            }
            if ((staged.UnrealTargetDirectory is not null || otherPlan.UnrealTargetDirectory is not null)
                && (!existingMod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                    || !other.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)))
            {
                warnings.Add($"Nie można potwierdzić przyszłej ścieżki wdrożenia UE dla moda „{other.Name}” w planowanym zestawie.");
                continue;
            }

            foreach (var (destination, newSource) in staged.Files)
            {
                if (!otherPlan.Files.TryGetValue(destination, out var otherSource))
                    continue;

                var newHash = await HashFileAsync(paths.ModsDirectory, newSource, cancellationToken);
                var otherHash = await HashFileAsync(paths.ModsDirectory, otherSource, cancellationToken);
                if (newHash.Equals(otherHash, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (previous.Files.TryGetValue(destination, out var previousSource))
                {
                    var previousHash = await HashFileAsync(
                        paths.ModsDirectory, previousSource, cancellationToken);
                    if (!previousHash.Equals(otherHash, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                conflicts.Add(new StagedFileConflict(other.Id, destination));
            }
        }

        return new StagedFileConflictResult(conflicts, verified, warnings)
        {
            RegistrySnapshot = registry.Where(entry => verifiedDeployments.Contains(entry.ModId)).ToArray(),
            VerifiedDeploymentIds = verifiedDeployments,
            UnrealTargetDirectory = staged.UnrealTargetDirectory
        };
    }

    public static void RevalidateUnrealTarget(Game game, StagedFileConflictResult result)
    {
        if (result.UnrealTargetDirectory is not { } target)
            return;

        var current = ModLibraryService.ResolvePakDirectory(game.InstallPath);
        ModLibraryService.EnsureNoReparsePoints(game.InstallPath, current);
        if (!PathComparer.Equals(target, current))
            throw new InvalidOperationException("Katalog wdrożenia UE zmienił się podczas preflight konfliktów.");
    }

    public static async Task RevalidateDeploymentsAsync(
        IAppDataPaths paths,
        Game game,
        IReadOnlyList<Mod> mods,
        StagedFileConflictResult result,
        CancellationToken cancellationToken)
    {
        RevalidateUnrealTarget(game, result);
        if (result.RegistrySnapshot is null || result.VerifiedDeploymentIds.Count == 0)
            return;

        var registry = await ModLibraryService.LoadRegistryByGameAsync(paths, game.Id, cancellationToken);
        var ids = result.VerifiedDeploymentIds.ToHashSet();
        var original = result.RegistrySnapshot
            .OrderBy(entry => entry.ModId)
            .ThenBy(entry => entry.DestinationPath, PathComparer)
            .ToArray();
        var current = registry.Where(entry => ids.Contains(entry.ModId))
            .OrderBy(entry => entry.ModId)
            .ThenBy(entry => entry.DestinationPath, PathComparer)
            .ToArray();
        if (!original.SequenceEqual(current))
            throw new InvalidOperationException("Rejestr wdrożeń zmienił się podczas preflight konfliktów.");

        foreach (var id in ids)
        {
            var mod = mods.SingleOrDefault(candidate => candidate.Id == id)
                ?? throw new InvalidOperationException("Lista modów zmieniła się podczas preflight konfliktów.");
            var workDirectory = ModLibraryService.GetWorkDirectory(mod.ArchivePath!, false);
            var expected = await ReadPlanAsync(paths, game, mod, workDirectory, cancellationToken);
            if (expected is null || await ReadVerifiedDeploymentPlanAsync(
                    game, mod, workDirectory, expected.Files.Values, current, cancellationToken) is null)
            {
                throw new InvalidOperationException(
                    $"Nie można ponownie potwierdzić wdrożenia moda „{mod.Name}” przed aktualizacją.");
            }
        }
    }

    private static async Task<IReadOnlyDictionary<string, string>?> ReadVerifiedDeploymentPlanAsync(
        Game game,
        Mod mod,
        string workDirectory,
        IEnumerable<string> expectedSources,
        IReadOnlyList<ModDeploymentFile> registry,
        CancellationToken cancellationToken)
    {
        var records = registry.Where(entry => entry.ModId == mod.Id).ToArray();
        if (records.Length == 0)
            return null;

        var plan = new Dictionary<string, string>(PathComparer);
        try
        {
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(record.SourcePath)
                    || string.IsNullOrWhiteSpace(record.DestinationPath)
                    || record.Sha256.Length != 64
                    || !(record.Method.Equals("COPY", StringComparison.OrdinalIgnoreCase)
                        || record.Method.Equals("SHARED", StringComparison.OrdinalIgnoreCase)
                        || record.Method.Equals("HARDLINK", StringComparison.OrdinalIgnoreCase)
                        || record.Method.Equals("UNCHANGED", StringComparison.OrdinalIgnoreCase)))
                    return null;
                var source = Path.GetFullPath(record.SourcePath);
                var destination = Path.GetFullPath(record.DestinationPath);
                ModLibraryService.EnsureNoReparsePoints(workDirectory, source);
                ModLibraryService.EnsureNoReparsePoints(game.InstallPath, destination);
                if (!File.Exists(source) || !File.Exists(destination)
                    || new FileInfo(source).Length != record.Size
                    || new FileInfo(destination).Length != record.Size
                    || !plan.TryAdd(destination, source))
                    return null;
                var sourceHash = await HashFileAsync(workDirectory, source, cancellationToken);
                var destinationHash = await HashFileAsync(game.InstallPath, destination, cancellationToken);
                if (!sourceHash.Equals(record.Sha256, StringComparison.OrdinalIgnoreCase)
                    || !destinationHash.Equals(record.Sha256, StringComparison.OrdinalIgnoreCase))
                    return null;
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }

        var expected = expectedSources.Select(Path.GetFullPath).ToHashSet(PathComparer);
        if (plan.Count != expected.Count || !expected.SetEquals(plan.Values))
            return null;

        return plan;
    }

    private static async Task<FilePlan?> ReadPlanAsync(
        IAppDataPaths paths,
        Game game,
        Mod mod,
        string workDirectory,
        CancellationToken cancellationToken)
    {
        var preservesGodotZip = mod.Format.Equals("ZIP", StringComparison.OrdinalIgnoreCase)
            && (mod.ModType.Equals("Godot Mod Loader", StringComparison.OrdinalIgnoreCase)
                || mod.ModType.Equals("Mod Godot", StringComparison.OrdinalIgnoreCase)
                || mod.ModType.Equals("Struktura mods-unpacked", StringComparison.OrdinalIgnoreCase));
        if (preservesGodotZip || ModLibraryService.IsManagedLoaderMod(mod)
            || !Directory.Exists(workDirectory))
            return null;

        ModLibraryService.EnsureNoReparsePoints(paths.ModsDirectory, workDirectory);
        var scannedFiles = RelayShieldService.EnumerateScanFiles(workDirectory, cancellationToken)
            .Take(MaximumWorkFiles + 1)
            .ToArray();
        if (scannedFiles.Length > MaximumWorkFiles)
            return null;

        return await Task.Run<FilePlan?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = UnityModManifestInspector.Inspect(workDirectory);
            var bepInEx = BepInExInspector.InspectModDirectory(workDirectory, manifest);
            var melon = MelonLoaderInspector.InspectModDirectory(workDirectory, manifest);
            if (!bepInEx.IsMod && !melon.IsMod
                && !bepInEx.IsFrameworkPackage
                && (game.EngineName.Contains("Unreal", StringComparison.OrdinalIgnoreCase)
                    || game.EngineName.Equals("UE", StringComparison.OrdinalIgnoreCase))
                && !ModLibraryService.IsGodotMod(mod))
            {
                if (scannedFiles.Any(file => Path.GetExtension(file).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                    || Path.GetExtension(file).Equals(".rar", StringComparison.OrdinalIgnoreCase)
                    || Path.GetExtension(file).Equals(".7z", StringComparison.OrdinalIgnoreCase)))
                    return null;

                var target = ModLibraryService.ResolvePakDirectory(game.InstallPath);
                ModLibraryService.EnsureNoReparsePoints(game.InstallPath, target);
                var unrealFiles = new Dictionary<string, string>(PathComparer);
                foreach (var source in scannedFiles.Where(ModLibraryService.IsUnrealDeploymentFile))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ModLibraryService.EnsureNoReparsePoints(workDirectory, source);
                    var destination = Path.GetFullPath(Path.Combine(target, Path.GetFileName(source)));
                    ModLibraryService.EnsureNoReparsePoints(game.InstallPath, destination);
                    if (!unrealFiles.TryAdd(destination, source))
                        return null;
                }
                return unrealFiles.Count == 0 ? null : new FilePlan(unrealFiles, target);
            }

            if (bepInEx.IsMod == melon.IsMod
                || bepInEx.IsMod && bepInEx.MetadataError is not null
                || melon.IsMod && melon.MetadataError is not null)
                return null;

            if (bepInEx.IsMod && HasAmbiguousBepInExLayout(workDirectory, scannedFiles))
                return null;

            var files = bepInEx.IsMod
                ? bepInEx.Files.Select(file => (file.SourcePath, file.DestinationRelativePath))
                : melon.Files.Select(file => (file.SourcePath, file.DestinationRelativePath));
            var plan = new Dictionary<string, string>(PathComparer);
            foreach (var (source, relativeDestination) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ModLibraryService.EnsureNoReparsePoints(workDirectory, source);
                var destination = Path.GetFullPath(Path.Combine(game.InstallPath, relativeDestination));
                ModLibraryService.EnsureNoReparsePoints(game.InstallPath, destination);
                if (!plan.TryAdd(destination, source))
                    return null;
            }
            return plan.Count == 0 ? null : new FilePlan(plan);
        }, cancellationToken);
    }

    private static bool HasAmbiguousBepInExLayout(string workDirectory, IReadOnlyList<string> files)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(workDirectory, file);
            var segments = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var index = Array.FindIndex(segments,
                segment => segment.Equals("BepInEx", StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                if (Path.GetExtension(file).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                    return true;
                continue;
            }
            if (index + 1 >= segments.Length)
                continue;
            var category = segments[index + 1];
            if (!category.Equals("plugins", StringComparison.OrdinalIgnoreCase)
                && !category.Equals("patchers", StringComparison.OrdinalIgnoreCase)
                && !category.Equals("config", StringComparison.OrdinalIgnoreCase))
                continue;
            roots.Add(string.Join(Path.DirectorySeparatorChar, segments.Take(index)));
            if (!destinations.Add(Path.Combine(segments.Skip(index).ToArray())))
                return true;
        }
        return roots.Count > 1;
    }

    private static async Task<string> HashFileAsync(
        string warehouseDirectory,
        string path,
        CancellationToken cancellationToken)
    {
        ModLibraryService.EnsureNoReparsePoints(warehouseDirectory, path);
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }
}
