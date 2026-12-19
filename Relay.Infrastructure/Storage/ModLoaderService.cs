using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class ModLoaderService : IModLoaderService
{
    private const long MaximumAssetSize = 4L * 1024 * 1024 * 1024;
    private const string GitHubApi = "https://api.github.com/repos/";
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();
    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.IgnoreCase);
    private readonly IAppDataPaths _paths;
    private readonly IGameEngineDetector _engineDetector;
    private readonly IModLibraryService _modLibrary;
    private readonly IModRepository _modRepository;
    private readonly IModWarehouseService _warehouse;
    private readonly IModShieldResults _shieldResults;
    private readonly IRunningGameDetector _runningGameDetector;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, Mod> _preparedPackages = new();

    private sealed record ReleaseAsset(
        string Version,
        string Name,
        string Url,
        string Sha256,
        long Size,
        bool IsPrerelease);

    public ModLoaderService(
        IAppDataPaths paths,
        IGameEngineDetector engineDetector,
        IModLibraryService modLibrary,
        IModRepository modRepository,
        IModWarehouseService warehouse,
        IModShieldResults shieldResults,
        IRunningGameDetector runningGameDetector,
        HttpClient? httpClient = null)
    {
        _paths = paths;
        _engineDetector = engineDetector;
        _modLibrary = modLibrary;
        _modRepository = modRepository;
        _warehouse = warehouse;
        _shieldResults = shieldResults;
        _runningGameDetector = runningGameDetector;
        _httpClient = httpClient ?? SharedHttpClient;
    }

    public async Task<ModLoaderPreparationResult> PrepareInstallAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mod);
        if (mod.GameId != game.Id)
            throw new ArgumentException("The mod does not belong to the selected game.", nameof(mod));

        var metadata = InspectRequiredLoader(mod);
        if (metadata.Loader is null)
        {
            return new ModLoaderPreparationResult
            {
                IsLoaderMod = false,
                Plan = null,
                ErrorMessage = metadata.Error
            };
        }

        if (metadata.Error is not null)
        {
            return new ModLoaderPreparationResult
            {
                IsLoaderMod = true,
                Plan = null,
                ErrorMessage = metadata.Error
            };
        }

        var workDirectory = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(mod.ArchivePath!))!,
            "_work");
        var manifest = UnityModManifestInspector.Inspect(workDirectory);
        if (manifest.Game is not null
            && !UnityModManifestInspector.IsTargetGame(manifest.Game, game))
        {
            return PreparationError(
                $"Manifest moda wskazuje grę „{manifest.Game}”, a wybrano „{game.Name}”.");
        }

        var engine = await _engineDetector.DetectAsync(game.InstallPath, cancellationToken);
        if (!engine.Status.Equals("UN", StringComparison.OrdinalIgnoreCase))
        {
            return PreparationError(
                $"Mod Loader wymaga gry Unity. Wykryty status silnika: {engine.Status}.");
        }
        if (engine.UnityRuntime is not ("Mono" or "IL2CPP"))
            return PreparationError("Relay nie potwierdził, czy gra Unity używa Mono czy IL2CPP.");
        if (engine.Architecture is not ("x86" or "x64"))
            return PreparationError("Relay nie potwierdził architektury gry x86/x64.");
        if (string.IsNullOrWhiteSpace(engine.EngineVersion))
            return PreparationError("Nie udało się odczytać wersji Unity; wybór loadera został wstrzymany.");
        var unityMajorText = Regex.Match(engine.EngineVersion, @"\d+").Value;
        if (!int.TryParse(unityMajorText, out var unityMajor) || unityMajor < 3)
            return PreparationError($"Nieobsługiwana lub nierozpoznana wersja Unity: {engine.EngineVersion}.");

        var bepinex = BepInExInspector.DetectInstallation(game.InstallPath, game.ExecutablePath);
        var melonLoader = MelonLoaderInspector.DetectInstallation(game.InstallPath, game.ExecutablePath);
        if (bepinex.IsInstalled && melonLoader.IsInstalled)
        {
            return PreparationError(
                "Wykryto jednocześnie BepInEx i MelonLoader. Relay nie doinstaluje ani nie zmieni loadera przy takim konflikcie.");
        }

        var selectedLoader = metadata.Loader.Value;
        var otherLoaderPresent = selectedLoader == ManagedModLoader.BepInEx
            ? melonLoader.IsInstalled || HasPartialMelonLoader(game.InstallPath)
            : bepinex.IsInstalled || HasPartialBepInEx(game.InstallPath);
        if (otherLoaderPresent)
        {
            return PreparationError(
                "Wykryto pliki innego loadera. Relay nie zainstaluje BepInEx i MelonLoader jednocześnie.");
        }

        var targetInstallationPresent = selectedLoader == ManagedModLoader.BepInEx
            ? bepinex.IsInstalled
            : melonLoader.IsInstalled;
        var requestedRuntime = selectedLoader == ManagedModLoader.BepInEx
            ? metadata.BepInEx!.Runtime
            : metadata.MelonLoader!.Runtime;
        var requestedArchitecture = selectedLoader == ManagedModLoader.BepInEx
            ? metadata.BepInEx!.Architecture
            : metadata.MelonLoader!.Architecture;
        if (requestedRuntime is "Mono" or "IL2CPP"
            && !requestedRuntime.Equals(engine.UnityRuntime, StringComparison.OrdinalIgnoreCase))
        {
            return PreparationError(
                $"Mod wymaga {requestedRuntime}, a gra działa na {engine.UnityRuntime}.");
        }
        if (requestedArchitecture is not null and not "AnyCPU"
            && !requestedArchitecture.Equals(engine.Architecture, StringComparison.OrdinalIgnoreCase))
        {
            return PreparationError(
                $"Mod wymaga architektury {requestedArchitecture}, a gra ma {engine.Architecture}.");
        }

        var compatibilityError = selectedLoader == ManagedModLoader.BepInEx
            ? GetBepInExCompatibilityError(metadata.BepInEx!, bepinex)
            : MelonLoaderInspector.GetCompatibilityError(metadata.MelonLoader!, melonLoader);
        if (targetInstallationPresent && compatibilityError is null)
        {
            return new ModLoaderPreparationResult
            {
                IsLoaderMod = true,
                Plan = null,
                ErrorMessage = null
            };
        }

        var requiredMajor = metadata.BepInEx?.RequiredMajorVersion;
        if (selectedLoader == ManagedModLoader.BepInEx
            && requiredMajor is not null and not (5 or 6))
        {
            return PreparationError($"Nieobsługiwana wymagana wersja BepInEx {requiredMajor}.");
        }
        var bepInExMajor = selectedLoader == ManagedModLoader.BepInEx
            ? requiredMajor ?? (engine.UnityRuntime == "IL2CPP" ? 6 : 5)
            : (int?)null;
        if (bepInExMajor == 5 && engine.UnityRuntime == "IL2CPP")
        {
            return PreparationError(
                "BepInEx 5 obsługuje tu wyłącznie Unity Mono; dla tego moda wymagane jest BepInEx 6.");
        }

        var asset = await FindOfficialAssetAsync(
            selectedLoader,
            bepInExMajor,
            engine.UnityRuntime,
            engine.Architecture,
            cancellationToken);
        var plan = new ModLoaderInstallPlan
        {
            GameId = game.Id,
            ModId = mod.Id,
            Loader = selectedLoader,
            Version = asset.Version,
            AssetName = asset.Name,
            AssetUrl = asset.Url,
            AssetSha256 = asset.Sha256,
            AssetSize = asset.Size,
            Runtime = engine.UnityRuntime,
            Architecture = engine.Architecture,
            UnityVersion = engine.EngineVersion,
            IsPrerelease = asset.IsPrerelease,
            ReplacesExistingLoader = targetInstallationPresent
                || (selectedLoader == ManagedModLoader.BepInEx
                    ? HasPartialBepInEx(game.InstallPath)
                    : HasPartialMelonLoader(game.InstallPath))
        };
        return new ModLoaderPreparationResult
        {
            IsLoaderMod = true,
            Plan = plan,
            ErrorMessage = null
        };
    }

    private static string? GetBepInExCompatibilityError(
        BepInExModMetadata mod,
        BepInExInstallation installation)
    {
        var error = BepInExInspector.GetCompatibilityError(mod, installation);
        if (error is not null)
            return error;
        if ((mod.Runtime is "Mono" or "IL2CPP")
            && installation.Runtime is not ("Mono" or "IL2CPP"))
        {
            return "Nie udało się potwierdzić runtime'u istniejącego BepInEx.";
        }
        if (mod.Architecture is "x86" or "x64"
            && installation.Architecture is not ("x86" or "x64"))
        {
            return "Nie udało się potwierdzić architektury istniejącego BepInEx.";
        }
        return null;
    }

    public async Task<ModLoaderInstallResult> InstallAsync(
        Game game,
        Mod mod,
        ModLoaderInstallPlan plan,
        IReadOnlyCollection<string> confirmedExistingFiles,
        CancellationToken cancellationToken = default,
        bool installationConfirmed = false)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(confirmedExistingFiles);
        if (plan.GameId != game.Id || plan.ModId != mod.Id)
            throw new InvalidOperationException("Plan loadera nie odpowiada wybranej grze ani modowi.");
        if (!mod.GameId.Equals(game.Id))
            throw new InvalidOperationException("Mod nie należy do wybranej gry.");
        if (!Enum.IsDefined(plan.Loader))
            throw new InvalidDataException("Plan zawiera nieobsługiwany mod loader.");
        var engine = await _engineDetector.DetectAsync(game.InstallPath, cancellationToken);
        if (!engine.Status.Equals("UN", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(engine.UnityRuntime, plan.Runtime, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(engine.Architecture, plan.Architecture, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(engine.EngineVersion, plan.UnityVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Właściwości gry różnią się od tych użytych do wyboru loadera. Ponownie wykryj loader przed instalacją.");
        }
        if (plan.Runtime is not ("Mono" or "IL2CPP")
            || plan.Architecture is not ("x86" or "x64")
            || string.IsNullOrWhiteSpace(plan.UnityVersion))
        {
            throw new InvalidDataException("Plan loadera nie zawiera potwierdzonego runtime'u, architektury i wersji Unity.");
        }
        var isBepInEx5 = IsMajorTag(plan.Version, 5);
        var isBepInEx6 = IsMajorTag(plan.Version, 6);
        if (plan.Loader == ManagedModLoader.BepInEx && !isBepInEx5 && !isBepInEx6)
            throw new InvalidDataException("Wersja BepInEx w planie nie jest obsługiwana.");
        if (plan.Loader == ManagedModLoader.BepInEx
            && isBepInEx5
            && plan.Runtime.Equals("IL2CPP", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("BepInEx 5 nie może zostać wybrany dla gry IL2CPP.");
        }
        var installedBepInEx = BepInExInspector.DetectInstallation(
            game.InstallPath,
            game.ExecutablePath);
        var installedMelonLoader = MelonLoaderInspector.DetectInstallation(
            game.InstallPath,
            game.ExecutablePath);
        if (installedBepInEx.IsInstalled && installedMelonLoader.IsInstalled)
        {
            throw new InvalidOperationException(
                "Wykryto jednocześnie BepInEx i MelonLoader. Relay wstrzymuje instalację.");
        }
        var otherLoaderPresent = plan.Loader == ManagedModLoader.BepInEx
            ? installedMelonLoader.IsInstalled || HasPartialMelonLoader(game.InstallPath)
            : installedBepInEx.IsInstalled || HasPartialBepInEx(game.InstallPath);
        if (otherLoaderPresent)
        {
            throw new InvalidOperationException(
                "Wykryto pliki innego loadera. Relay nie zainstaluje BepInEx i MelonLoader jednocześnie.");
        }
        if (await _runningGameDetector.IsRunningAsync(game, cancellationToken))
            throw new InvalidOperationException("Zamknij grę przed instalacją lub aktualizacją loadera.");
        if (!IsOfficialAssetUrl(plan.Loader, plan.AssetUrl))
            throw new InvalidDataException("Adres pobierania nie pochodzi z oficjalnych wydań wybranego loadera.");
        if (!Sha256Pattern.IsMatch(plan.AssetSha256))
            throw new InvalidDataException("Oficjalne wydanie nie zawiera prawidłowego SHA-256 assetu.");
        if (plan.AssetSize <= 0 || plan.AssetSize > MaximumAssetSize)
            throw new InvalidDataException("Rozmiar pakietu loadera przekracza dozwolony limit.");

        var operationKey = GetPreparedPackageKey(plan);
        if (!_preparedPackages.TryGetValue(operationKey, out var prepared))
        {
            var cachedArchive = await DownloadAndVerifyAsync(plan, cancellationToken);
            var loaderId = CreateLoaderId(game.Id, plan.Loader);
            var imported = await _modLibrary.ImportLoaderPackageAsync(
                game.Id,
                game.Name,
                game.InstallPath,
                cachedArchive,
                loaderId,
                cancellationToken);
            if (imported.ArchiveScan is null || imported.ExtractedScan is null)
                throw new InvalidOperationException("SHIELD nie zwrócił pełnych wyników skanowania pakietu loadera.");
            if (!string.Equals(imported.ArchiveScan.Sha256, plan.AssetSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Archiwum sprawdzone przez SHIELD nie odpowiada oficjalnemu SHA-256 loadera.");

            var loaderModType = $"Relay Managed Loader: {plan.Loader}";
            var existing = (await _modRepository.GetByGameAsync(game.Id, cancellationToken))
                .FirstOrDefault(candidate => candidate.Id == loaderId);
            var loaderMod = new Mod
            {
                Id = loaderId,
                GameId = game.Id,
                Name = $"{plan.Loader} (Relay)",
                Version = plan.Version,
                ArchivePath = imported.ArchivePath,
                ArchiveSize = imported.ArchiveSize,
                Format = imported.Format,
                ModType = loaderModType,
                Status = existing?.Status ?? "NIEZAINSTALOWANY",
                CopiedFilesJson = existing?.CopiedFilesJson,
                BackupFilesJson = existing?.BackupFilesJson,
                DeploymentFilesJson = existing?.DeploymentFilesJson,
                DeploymentMethod = existing?.DeploymentMethod ?? "Nieznana",
                ErrorMessage = existing?.ErrorMessage,
                Identity = imported.Identity ?? existing?.Identity
            };
            _warehouse.EnsureModFolder(game, loaderMod);
            await _shieldResults.RecordAsync(
                loaderMod,
                imported.ArchiveScan,
                imported.ExtractedScan,
                cancellationToken);
            prepared = loaderMod;
            _preparedPackages[operationKey] = prepared;
        }

        var currentScan = await _shieldResults.GetSummaryAsync(game.Id, [prepared], cancellationToken);
        if (currentScan.Clean != 1)
        {
            _preparedPackages.TryRemove(operationKey, out _);
            throw new InvalidOperationException("Pakiet loadera nie ma aktualnego, czystego wyniku SHIELD. Przygotuj instalację ponownie.");
        }

        var approved = new HashSet<string>(
            confirmedExistingFiles.Select(Path.GetFullPath),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var conflicts = await FindConflictingDestinationsAsync(
            prepared,
            game.InstallPath,
            cancellationToken);
        var unapprovedConflicts = conflicts.Where(path => !approved.Contains(path)).ToArray();
        if (!installationConfirmed || unapprovedConflicts.Length > 0)
        {
            return new ModLoaderInstallResult
            {
                IsInstalled = false,
                RequiresUserConfirmation = true,
                RequiresFileReplacementConfirmation = unapprovedConflicts.Length > 0,
                ExistingFiles = conflicts,
                ErrorMessage = unapprovedConflicts.Length > 0
                    ? "Pakiet koliduje z istniejącymi plikami. Potwierdź dokładnie wymienione pliki, aby Relay wykonał ich kopie zapasowe przed zastąpieniem."
                    : "Pakiet loadera został pobrany i przeskanowany przez SHIELD. Potwierdź jego instalację."
            };
        }

        var existingLoader = (await _modRepository.GetByGameAsync(game.Id, cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == prepared.Id);
        await _modRepository.UpsertAsync(prepared, cancellationToken);
        ModImportResult deployment;
        try
        {
            deployment = await _modLibrary.InstallManagedLoaderAsync(
                prepared,
                game.InstallPath,
                approved,
                cancellationToken);
        }
        catch
        {
            if (existingLoader is null)
                await _modRepository.DeleteAsync(prepared.Id, CancellationToken.None);
            else
                await _modRepository.UpsertAsync(existingLoader, CancellationToken.None);
            throw;
        }

        if (deployment.RequiresFileReplacementConfirmation)
        {
            if (existingLoader is null)
                await _modRepository.DeleteAsync(prepared.Id, CancellationToken.None);
            else
                await _modRepository.UpsertAsync(existingLoader, CancellationToken.None);
            return new ModLoaderInstallResult
            {
                IsInstalled = false,
                RequiresUserConfirmation = true,
                RequiresFileReplacementConfirmation = true,
                ExistingFiles = deployment.ExistingFiles,
                Deployment = deployment,
                ErrorMessage = deployment.ErrorMessage
            };
        }

        var updated = prepared with
        {
            Status = deployment.Status,
            CopiedFilesJson = JsonSerializer.Serialize(deployment.CopiedFiles),
            BackupFilesJson = JsonSerializer.Serialize(deployment.BackupFiles),
            DeploymentFilesJson = JsonSerializer.Serialize(deployment.DeploymentFiles),
            DeploymentMethod = deployment.DeploymentMethod,
            ErrorMessage = deployment.ErrorMessage
        };
        await _modRepository.UpsertAsync(updated, cancellationToken);
        if (deployment.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
        {
            _preparedPackages.TryRemove(operationKey, out _);
            return new ModLoaderInstallResult
            {
                IsInstalled = true,
                RequiresFileReplacementConfirmation = false,
                Deployment = deployment
            };
        }

        if (existingLoader is null)
            await _modRepository.DeleteAsync(updated.Id, cancellationToken);
        else
            await _modRepository.UpsertAsync(existingLoader, cancellationToken);
        return new ModLoaderInstallResult
        {
            IsInstalled = false,
            RequiresFileReplacementConfirmation = false,
            Deployment = deployment,
            ErrorMessage = deployment.ErrorMessage ?? "Instalacja loadera nie została ukończona."
        };
    }

    private static ModLoaderPreparationResult PreparationError(string message) =>
        new()
        {
            IsLoaderMod = true,
            Plan = null,
            ErrorMessage = message
        };

    private static (ManagedModLoader? Loader, BepInExModMetadata? BepInEx,
        MelonLoaderModMetadata? MelonLoader, string? Error) InspectRequiredLoader(Mod mod)
    {
        var isBepInEx = mod.ModType.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase);
        var isMelonLoader = mod.ModType.StartsWith("MelonLoader", StringComparison.OrdinalIgnoreCase);
        if (!isBepInEx && !isMelonLoader && string.IsNullOrWhiteSpace(mod.ArchivePath))
            return (null, null, null, null);
        if (string.IsNullOrWhiteSpace(mod.ArchivePath))
        {
            var loader = isBepInEx ? ManagedModLoader.BepInEx : ManagedModLoader.MelonLoader;
            return (loader, null, null, "Brak archiwum moda do sprawdzenia.");
        }
        if (!isBepInEx && !isMelonLoader && !File.Exists(mod.ArchivePath))
        {
            return (null, null, null, null);
        }
        if (!File.Exists(mod.ArchivePath))
            return (null, null, null, "Brak archiwum moda do sprawdzenia.");
        var workDirectory = Path.Combine(Path.GetDirectoryName(mod.ArchivePath)!, "_work");
        var bepInEx = BepInExInspector.InspectModDirectory(workDirectory);
        var melonLoader = MelonLoaderInspector.InspectModDirectory(workDirectory);
        if (bepInEx.IsMod && melonLoader.IsMod)
            return (null, bepInEx, melonLoader,
                "Mod odwołuje się jednocześnie do BepInEx i MelonLoader; Relay nie wybierze loadera w ciemno.");
        if (bepInEx.IsMod || mod.ModType.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase))
        {
            if (!bepInEx.IsMod)
                return (ManagedModLoader.BepInEx, bepInEx, null,
                    "Nie udało się odczytać metadanych DLL ani struktury archiwum BepInEx.");
            if (bepInEx.MetadataError is not null)
                return (ManagedModLoader.BepInEx, bepInEx, null, bepInEx.MetadataError);
            return (ManagedModLoader.BepInEx, bepInEx, null, null);
        }
        if (melonLoader.IsMod || mod.ModType.StartsWith("MelonLoader", StringComparison.OrdinalIgnoreCase))
        {
            if (!melonLoader.IsMod)
                return (ManagedModLoader.MelonLoader, null, melonLoader,
                    "Nie udało się odczytać metadanych DLL ani struktury archiwum MelonLoader.");
            if (melonLoader.MetadataError is not null)
                return (ManagedModLoader.MelonLoader, null, melonLoader, melonLoader.MetadataError);
            return (ManagedModLoader.MelonLoader, null, melonLoader, null);
        }
        return (null, null, null, null);
    }

    private async Task<ReleaseAsset> FindOfficialAssetAsync(
        ManagedModLoader loader,
        int? bepInExMajor,
        string runtime,
        string architecture,
        CancellationToken cancellationToken)
    {
        var repository = loader == ManagedModLoader.BepInEx
            ? "BepInEx/BepInEx"
            : "LavaGang/MelonLoader";
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{GitHubApi}{repository}/releases?per_page=100");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("Relay-ModLoader/1.0");
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Oficjalne GitHub Releases zwróciło nieprawidłowy format.");

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (ReadBoolean(release, "draft"))
                continue;
            var isPrerelease = ReadBoolean(release, "prerelease");
            var tag = ReadString(release, "tag_name");
            if (string.IsNullOrWhiteSpace(tag) || !IsReleaseSuitable(loader, bepInExMajor, tag, isPrerelease))
                continue;
            var asset = SelectAsset(
                release,
                loader,
                bepInExMajor,
                runtime,
                architecture);
            if (asset is not null)
                return asset with { Version = tag.TrimStart('v', 'V'), IsPrerelease = isPrerelease };
        }

        throw new InvalidOperationException(
            $"Nie znaleziono oficjalnego pakietu {loader} dla Unity {runtime} {architecture}.");
    }

    private static bool IsReleaseSuitable(
        ManagedModLoader loader,
        int? bepInExMajor,
        string tag,
        bool isPrerelease)
    {
        if (loader == ManagedModLoader.MelonLoader)
            return !isPrerelease;
        if (bepInExMajor == 5)
            return !isPrerelease && IsMajorTag(tag, 5);
        return bepInExMajor == 6 && IsMajorTag(tag, 6);
    }

    private static ReleaseAsset? SelectAsset(
        JsonElement release,
        ManagedModLoader loader,
        int? bepInExMajor,
        string runtime,
        string architecture)
    {
        if (!release.TryGetProperty("assets", out var assets)
            || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            var name = ReadString(asset, "name");
            var url = ReadString(asset, "browser_download_url");
            var digest = ReadString(asset, "digest");
            var size = ReadInt64(asset, "size");
            if (string.IsNullOrWhiteSpace(name)
                || string.IsNullOrWhiteSpace(url)
                || size <= 0
                || size > MaximumAssetSize
                || !IsOfficialAssetUrl(loader, url)
                || !HasArchitecture(name, architecture))
            {
                continue;
            }

            if (loader == ManagedModLoader.BepInEx && bepInExMajor == 6)
            {
                var requiredRuntime = runtime == "IL2CPP" ? "IL2CPP" : "Mono";
                if (!name.Contains($"Unity.{requiredRuntime}", StringComparison.OrdinalIgnoreCase)
                    || !name.Contains("win", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            else if (loader == ManagedModLoader.BepInEx)
            {
                if (!name.Contains("win", StringComparison.OrdinalIgnoreCase)
                    || !name.Contains("BepInEx", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            else if (!name.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(digest)
                || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                || !Sha256Pattern.IsMatch(digest["sha256:".Length..]))
            {
                throw new InvalidDataException(
                    $"Oficjalny asset {name} nie udostępnia prawidłowego SHA-256.");
            }

            var version = ReadString(release, "tag_name") ?? string.Empty;
            return new ReleaseAsset(
                version,
                name,
                url,
                digest["sha256:".Length..].ToUpperInvariant(),
                size,
                ReadBoolean(release, "prerelease"));
        }
        return null;
    }

    private async Task<string> DownloadAndVerifyAsync(
        ModLoaderInstallPlan plan,
        CancellationToken cancellationToken)
    {
        _paths.EnsureDirectories();
        var versionDirectory = Path.Combine(
            _paths.LoadersDirectory,
            plan.Loader.ToString(),
            SanitizePathSegment(plan.Version));
        Directory.CreateDirectory(versionDirectory);
        var assetName = Path.GetFileName(plan.AssetName);
        if (!assetName.Equals(plan.AssetName, StringComparison.Ordinal))
            throw new InvalidDataException("Nazwa assetu release jest nieprawidłowa.");
        var extension = Path.GetExtension(assetName);
        var cacheName = $"{Path.GetFileNameWithoutExtension(assetName)}-{plan.AssetSha256[..12]}{extension}";
        var destination = Path.Combine(versionDirectory, cacheName);
        if (File.Exists(destination)
            && (await CalculateSha256Async(destination, cancellationToken))
                .Equals(plan.AssetSha256, StringComparison.OrdinalIgnoreCase))
        {
            return destination;
        }

        var temporary = destination + $".{Guid.NewGuid():N}.partial";
        try
        {
            using var response = await _httpClient.GetAsync(
                plan.AssetUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();
            var finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is null || !IsGitHubAssetHost(finalUri))
                throw new InvalidDataException("GitHub przekierował asset na nieoficjalny host.");
            if (response.Content.Headers.ContentLength is { } contentLength
                && contentLength != plan.AssetSize)
            {
                throw new InvalidDataException("Rozmiar assetu różni się od metadanych GitHub Releases.");
            }

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             81920,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81920];
                long totalBytes = 0;
                int bytesRead;
                while ((bytesRead = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    totalBytes += bytesRead;
                    if (totalBytes > plan.AssetSize || totalBytes > MaximumAssetSize)
                        throw new InvalidDataException("Pobrany asset przekroczył zadeklarowany rozmiar.");
                    await target.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                }
            }

            var actualHash = await CalculateSha256Async(temporary, cancellationToken);
            if (!actualHash.Equals(plan.AssetSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Pobrany asset nie zgadza się z oficjalnym SHA-256.");
            if (new FileInfo(temporary).Length != plan.AssetSize)
                throw new InvalidDataException("Rozmiar pobranego assetu różni się od metadanych GitHub Releases.");
            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private async Task<IReadOnlyList<string>> FindConflictingDestinationsAsync(
        Mod loaderMod,
        string gameInstallPath,
        CancellationToken cancellationToken)
    {
        var archivePath = loaderMod.ArchivePath
            ?? throw new InvalidOperationException("Brak archiwum przygotowanego loadera.");
        var workDirectory = ModLibraryService.GetWorkDirectory(archivePath, loaderPackage: true);
        var gameRoot = Path.GetFullPath(gameInstallPath);
        var conflicts = new List<string>();
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var destinations = new HashSet<string>(GetLoaderDestinations(loaderMod, gameRoot), comparer);
        foreach (var source in Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.GetFullPath(Path.Combine(
                gameRoot,
                Path.GetRelativePath(workDirectory, source)));
            if (!destinations.Contains(destination))
                throw new InvalidDataException("Pakiet loadera zawiera nieoczekiwaną ścieżkę docelową.");
            if (!File.Exists(destination))
                continue;
            if (!await FilesAreSameAsync(source, destination, cancellationToken))
                conflicts.Add(destination);
        }

        return conflicts.Distinct(comparer).ToArray();
    }

    private IReadOnlyList<string> GetLoaderDestinations(Mod loaderMod, string gameInstallPath)
    {
        var archivePath = loaderMod.ArchivePath
            ?? throw new InvalidOperationException("Brak archiwum przygotowanego loadera.");
        var workDirectory = ModLibraryService.GetWorkDirectory(archivePath, loaderPackage: true);
        if (!Directory.Exists(workDirectory))
            throw new DirectoryNotFoundException("Rozpakowany pakiet loadera nie został odnaleziony.");
        var root = Path.GetFullPath(gameInstallPath);
        var destinationPaths = new List<string>();
        foreach (var source in Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories))
        {
            var destination = Path.GetFullPath(Path.Combine(
                root,
                Path.GetRelativePath(workDirectory, source)));
            var relative = Path.GetRelativePath(root, destination);
            if (Path.IsPathRooted(relative)
                || relative.Equals("..", StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Pakiet loadera zawiera ścieżkę poza folderem gry.");
            }
            destinationPaths.Add(destination);
        }
        return destinationPaths;
    }

    private static async Task<bool> FilesAreSameAsync(
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(destination))
            return false;
        var sourceInfo = new FileInfo(source);
        var destinationInfo = new FileInfo(destination);
        if (sourceInfo.Length != destinationInfo.Length)
            return false;
        return (await CalculateSha256Async(source, cancellationToken))
            .Equals(await CalculateSha256Async(destination, cancellationToken), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> CalculateSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static bool HasPartialBepInEx(string root) =>
        Directory.Exists(Path.Combine(root, "BepInEx"))
        || File.Exists(Path.Combine(root, "winhttp.dll"))
        || File.Exists(Path.Combine(root, "doorstop_config.ini"));

    private static bool HasPartialMelonLoader(string root) =>
        Directory.Exists(Path.Combine(root, "MelonLoader"))
        || File.Exists(Path.Combine(root, "version.dll"));

    private static bool IsMajorTag(string tag, int major) =>
        Regex.IsMatch(tag, $@"^v?{major}(?:\.|$)", RegexOptions.IgnoreCase);

    private static bool HasArchitecture(string assetName, string architecture)
    {
        var name = assetName.Replace('_', '-').ToLowerInvariant();
        return architecture switch
        {
            "x64" => name.Contains("x64") || name.Contains("amd64"),
            "x86" => name.Contains("x86")
                && !name.Contains("x86-64")
                && !name.Contains("x86_64"),
            _ => false
        };
    }

    private static bool IsOfficialAssetUrl(ManagedModLoader loader, string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var repositoryPath = loader == ManagedModLoader.BepInEx
            ? "/BepInEx/BepInEx/releases/download/"
            : "/LavaGang/MelonLoader/releases/download/";
        return uri.AbsolutePath.StartsWith(repositoryPath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGitHubAssetHost(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static string GetPreparedPackageKey(ModLoaderInstallPlan plan) =>
        $"{plan.GameId:N}:{plan.ModId:N}:{plan.Loader}:{plan.Version}:{plan.AssetSha256}";

    private static Guid CreateLoaderId(Guid gameId, ManagedModLoader loader)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{gameId:N}:{loader}"));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value.Select(character =>
            invalid.Contains(character) || character is '/' or '\\' ? '_' : character).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
            throw new InvalidDataException("Wersja loadera nie może być użyta jako nazwa katalogu.");
        return sanitized;
    }

    private static bool ReadBoolean(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.True;

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static long ReadInt64(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.TryGetInt64(out var value)
            ? value
            : 0;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Relay-ModLoader/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}
