using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Logging;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using System.Text.Json;
using System.Text;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Relay.Infrastructure.Storage;

public sealed class ModLibraryService : IModLibraryService
{
    private static readonly HashSet<string> UnrealDeploymentExtensions =
        new([".pak", ".ucas", ".utoc", ".sig"], StringComparer.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    private readonly AppDataPaths _paths;
    private readonly IModWarehouseService _warehouse;
    private readonly IRelayShieldService _relayShield;
    private readonly IGameBackupService _gameBackups;
    private readonly IGameRepository? _gameRepository;
    private readonly IGameOperationState? _gameOperations;
    private readonly IRunningGameDetector _runningGameDetector;
    private readonly IModRepository? _modRepository;
    private readonly IModInstallTransactionCommitter? _installTransactionCommitter;
    private readonly IGameEngineDetector? _engineDetector;
    private readonly IModShieldResults _shieldResults;
    private readonly IOperationLogger _logger;
    private readonly IConnectService? _connectService;
    private readonly IDiagnosticsService? _diagnostics;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _archiveImportLocks = new();

    public ModLibraryService(
        AppDataPaths? paths = null,
        IModWarehouseService? warehouse = null,
        IRelayShieldService? relayShield = null,
        IGameBackupService? gameBackups = null,
        IGameRepository? gameRepository = null,
        IGameOperationState? gameOperations = null,
        IRunningGameDetector? runningGameDetector = null,
        IModRepository? modRepository = null,
        IGameEngineDetector? engineDetector = null,
        IModShieldResults? shieldResults = null,
        IOperationLogger? logger = null,
        IConnectService? connectService = null,
        IDiagnosticsService? diagnostics = null,
        IModInstallTransactionCommitter? installTransactionCommitter = null)
    {
        _paths = paths ?? new AppDataPaths();
        _warehouse = warehouse ?? new ModWarehouseService(_paths);
        _relayShield = relayShield ?? new RelayShieldService(_paths);
        _gameBackups = gameBackups ?? new GameBackupService(_paths);
        _gameRepository = gameRepository;
        _gameOperations = gameOperations;
        _runningGameDetector = runningGameDetector ?? new RunningGameDetector();
        _modRepository = modRepository;
        _installTransactionCommitter = installTransactionCommitter
            ?? modRepository as IModInstallTransactionCommitter;
        _engineDetector = engineDetector;
        _shieldResults = shieldResults ?? new ModShieldResults(_paths);
        _logger = logger ?? new FileOperationLogger(_paths);
        _connectService = connectService;
        _diagnostics = diagnostics;
    }

    private sealed record GodotArchiveMetadata(bool IsGodotMod, bool HasModsUnpacked, string ManifestPath);
    private sealed record PendingInstallTransaction(
        Guid TransactionId,
        Guid GameId,
        string GameName,
        Guid ModId,
        string ModName,
        string InstallPath,
        string PreviousRegistryJson);
    private sealed record InstallFileJournal(
        Guid Id,
        int Sequence,
        string SourcePath,
        string DestinationPath,
        string SourceSha256,
        bool OriginalExisted,
        string? OriginalBackupPath,
        string OriginalBackupSha256,
        long OriginalBackupSize,
        string StagingPath,
        IReadOnlyList<string> CreatedDirectories);

    private sealed class TemporaryDirectory(string path, IOperationLogger logger) : IAsyncDisposable
    {
        public string DirectoryPath { get; } = path;

        public ValueTask DisposeAsync() =>
            new(TemporaryPathCleanup.DeleteDirectoryAsync(
                DirectoryPath,
                "mod import staging directory",
                logger));
    }

    public Task<ModImportResult> ImportAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        CancellationToken cancellationToken = default) =>
        ImportCoreAsync(gameId, gameName, installPath, archivePath, null, false, cancellationToken);

    public Task<ModImportResult> ImportLoaderPackageAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        Guid modId,
        CancellationToken cancellationToken = default) =>
        ImportCoreAsync(gameId, gameName, installPath, archivePath, modId, true, cancellationToken);

    public Task<ModImportResult> PrepareUpdateArchiveAsync(
        Game game,
        Mod existingMod,
        string archivePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(existingMod);
        if (existingMod.GameId != game.Id)
            throw new InvalidOperationException("Aktualizowany mod nie należy do wybranej gry.");
        return ImportCoreAsync(
            game.Id,
            game.Name,
            game.InstallPath,
            archivePath,
            existingMod.Id,
            false,
            cancellationToken,
            existingMod,
            stageUpdateWorkDirectory: true);
    }

    private Task<ModImportResult> ImportCoreAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        Guid? requestedModId,
        bool isLoaderPackage,
        CancellationToken cancellationToken,
        Mod? existingMod = null,
        bool stageUpdateWorkDirectory = false) =>
        DiagnosticsPerformanceTracker.MeasureAsync(
            _diagnostics,
            _logger,
            "FAST INSTALL",
            stageUpdateWorkDirectory ? "PrepareUpdateArchive" : isLoaderPackage ? "LoaderImport" : "ImportAndAnalyze",
            null,
            () => ImportCoreWorkAsync(
                gameId,
                gameName,
                installPath,
                archivePath,
                requestedModId,
                isLoaderPackage,
                cancellationToken,
                existingMod,
                stageUpdateWorkDirectory),
            cancellationToken,
            gameIdOverride: gameId,
            gameNameOverride: gameName);

    private async Task<ModImportResult> ImportCoreWorkAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        Guid? requestedModId,
        bool isLoaderPackage,
        CancellationToken cancellationToken,
        Mod? existingMod = null,
        bool stageUpdateWorkDirectory = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameName);
        ArgumentException.ThrowIfNullOrWhiteSpace(installPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("Nie znaleziono archiwum moda.", archivePath);

        if (requestedModId.HasValue || isLoaderPackage || existingMod is not null || stageUpdateWorkDirectory)
        {
            return await ImportCoreLockedAsync(
                gameId, gameName, installPath, archivePath, requestedModId, isLoaderPackage,
                cancellationToken, existingMod, stageUpdateWorkDirectory);
        }

        var importLock = _archiveImportLocks.GetOrAdd(gameId, _ => new SemaphoreSlim(1, 1));
        await importLock.WaitAsync(cancellationToken);
        try
        {
            var duplicate = await FindExistingArchiveAsync(gameId, archivePath, cancellationToken);
            if (duplicate is not null)
                return CreateExistingImportResult(duplicate);

            var imported = await ImportCoreLockedAsync(
                gameId, gameName, installPath, archivePath, requestedModId, isLoaderPackage,
                cancellationToken, existingMod, stageUpdateWorkDirectory);
            if (_modRepository is not null)
            {
                await _modRepository.UpsertAsync(new Mod
                {
                    Id = imported.ModId,
                    GameId = gameId,
                    Name = imported.Name,
                    ArchivePath = imported.ArchivePath,
                    ArchiveSize = imported.ArchiveSize,
                    Format = imported.Format,
                    ModType = imported.ModType,
                    ErrorMessage = imported.CompatibilityMessage,
                    Status = imported.Status,
                    Identity = imported.Identity
                }, cancellationToken);
            }
            return imported;
        }
        finally
        {
            importLock.Release();
        }
    }

    private async Task<Mod?> FindExistingArchiveAsync(
        Guid gameId,
        string archivePath,
        CancellationToken cancellationToken)
    {
        if (_modRepository is null)
            return null;

        var archiveHash = await RelayShieldService.CalculateTargetHashAsync(archivePath, cancellationToken);
        var fullArchivePath = Path.GetFullPath(archivePath);
        foreach (var existing in await _modRepository.GetByGameAsync(gameId, cancellationToken))
        {
            if (string.IsNullOrWhiteSpace(existing.ArchivePath) || !File.Exists(existing.ArchivePath))
                continue;

            var samePath = string.Equals(
                Path.GetFullPath(existing.ArchivePath),
                fullArchivePath,
                StringComparison.OrdinalIgnoreCase);
            if (!samePath
                && !string.Equals(
                    existing.Identity?.ArchiveSha256,
                    archiveHash,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var storedHash = await RelayShieldService.CalculateTargetHashAsync(
                existing.ArchivePath,
                cancellationToken);
            if (string.Equals(storedHash, archiveHash, StringComparison.OrdinalIgnoreCase))
                return existing;
        }

        return null;
    }

    private static ModImportResult CreateExistingImportResult(Mod existing) =>
        new()
        {
            ModId = existing.Id,
            IsAlreadyInLibrary = true,
            ExistingMod = existing,
            Name = existing.Name,
            ArchivePath = existing.ArchivePath ?? string.Empty,
            ArchiveSize = existing.ArchiveSize,
            Format = existing.Format,
            ModType = existing.ModType,
            Status = existing.Status,
            CopiedFiles = [],
            BackupFiles = [],
            Identity = existing.Identity,
            CompatibilityMessage = existing.ErrorMessage
        };

    private async Task<ModImportResult> ImportCoreLockedAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        Guid? requestedModId,
        bool isLoaderPackage,
        CancellationToken cancellationToken,
        Mod? existingMod = null,
        bool stageUpdateWorkDirectory = false)
    {
        using var updateArchiveLease = stageUpdateWorkDirectory
            ? File.OpenHandle(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read)
            : null;
        using var operation = _gameOperations?.BeginOperation(gameId);
        cancellationToken.ThrowIfCancellationRequested();
        var shieldStatus = await _relayShield.GetStatusAsync(cancellationToken);
        if (!shieldStatus.IsAvailable
            || string.IsNullOrWhiteSpace(shieldStatus.MpCmdRunPath)
            || !shieldStatus.IsEnabled)
        {
            throw new InvalidOperationException(
                "Microsoft Defender Shield Relay 8.0 jest niedostępny. Dodanie moda zostało wstrzymane.");
        }

        var modId = requestedModId ?? Guid.NewGuid();
        var archiveName = Path.GetFileName(archivePath);
        var modName = existingMod?.Name ?? Path.GetFileNameWithoutExtension(archiveName);
        var game = (await ResolveGameAsync(gameId, installPath, cancellationToken)) with
        {
            Name = gameName
        };
        var mod = existingMod ?? new Mod
        {
            Id = modId,
            GameId = gameId,
            Name = modName,
            ArchiveSize = new FileInfo(archivePath).Length,
            Format = Path.GetExtension(archiveName).TrimStart('.').ToUpperInvariant(),
            Status = "NIEZAINSTALOWANY"
        };
        var archiveScan = await _relayShield.ScanAsync(archivePath, cancellationToken, gameId, modId);
        if (!IsConfirmedClean(archiveScan))
        {
            if (IsThreatOutcome(archiveScan))
            {
                var threatModName = Path.GetFileNameWithoutExtension(archivePath);
                throw new RelayShieldThreatException(
                    BuildShieldBlockMessage("archiwum", archiveScan),
                    archiveScan,
                    threatModName);
            }
            throw new InvalidOperationException(
                BuildShieldBlockMessage("archiwum", archiveScan));
        }
        if (stageUpdateWorkDirectory)
        {
            var scannedArchiveHash = await RelayShieldService.CalculateTargetHashAsync(archivePath, cancellationToken);
            if (string.IsNullOrWhiteSpace(archiveScan.Sha256)
                || !scannedArchiveHash.Equals(archiveScan.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Archiwum aktualizacji zmieniło się po skanowaniu SHIELD.");
            }
        }

        var godotArchiveMetadata = InspectGodotArchive(archivePath);
        var extractToWorkDirectory = !godotArchiveMetadata.IsGodotMod
            || BepInExInspector.ArchiveContainsModLayout(archivePath)
            || UnityModManifestInspector.ArchiveDeclaresLoader(archivePath);
        var reuseExtractedDirectory = !stageUpdateWorkDirectory
            && !isLoaderPackage
            && !Path.GetExtension(archivePath).Equals(".pck", StringComparison.OrdinalIgnoreCase)
            && extractToWorkDirectory;
        var temporaryDirectoryPath = reuseExtractedDirectory
            ? Path.Combine(
                _warehouse.EnsureModFolder(game, mod),
                ".relay-import-" + Guid.NewGuid().ToString("N"))
            : Path.Combine(
                Path.GetTempPath(),
                "Relay",
                "Shield",
                Guid.NewGuid().ToString("N"));
        await using var extractedDirectory = new TemporaryDirectory(temporaryDirectoryPath, _logger);
        Directory.CreateDirectory(extractedDirectory.DirectoryPath);
        _relayShield.ReportProgress(
            58,
            "SHIELD",
            "Bezpieczne rozpakowywanie archiwum.");
        RelayShieldScanResult folderScan;
        if (!Path.GetExtension(archivePath).Equals(".pck", StringComparison.OrdinalIgnoreCase))
        {
            await ExtractArchiveAsync(archivePath, extractedDirectory.DirectoryPath, cancellationToken);
            if (reuseExtractedDirectory)
                await ExtractNestedArchivesAsync(extractedDirectory.DirectoryPath, cancellationToken);
        }
        else
        {
            var tempPck = Path.Combine(extractedDirectory.DirectoryPath, Path.GetFileName(archivePath));
            await Task.Run(() => File.Copy(archivePath, tempPck, overwrite: false), cancellationToken);
        }

        folderScan = await _relayShield.ScanAsync(
            extractedDirectory.DirectoryPath,
            cancellationToken,
            gameId,
            modId);
        if (!IsConfirmedClean(folderScan))
        {
            if (IsThreatOutcome(folderScan))
            {
                throw new RelayShieldThreatException(
                    BuildShieldBlockMessage("rozpakowaną zawartość", folderScan),
                    folderScan,
                    modName);
            }
            throw new InvalidOperationException(
                BuildShieldBlockMessage("rozpakowaną zawartość", folderScan));
        }

        _relayShield.ReportProgress(
            92,
            "SHIELD",
            "Wynik bezpieczny. Umieszczanie moda w magazynie.");

        var storedArchivePath = await _warehouse.StoreArchiveAsync(game, mod, archivePath, cancellationToken);
        using var storedUpdateArchiveLease = stageUpdateWorkDirectory
            ? File.OpenHandle(storedArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read)
            : null;
        if (stageUpdateWorkDirectory)
        {
            var storedHash = await RelayShieldService.CalculateTargetHashAsync(storedArchivePath, cancellationToken);
            if (string.IsNullOrWhiteSpace(archiveScan.Sha256)
                || !storedHash.Equals(archiveScan.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Zapisane archiwum aktualizacji nie odpowiada plikowi skanowanemu przez SHIELD.");
            }
        }
        var modDirectory = Path.GetDirectoryName(storedArchivePath)!;

        var workDirectory = stageUpdateWorkDirectory
            ? Path.Combine(modDirectory, "_work-update-" + Guid.NewGuid().ToString("N"))
            : GetWorkDirectory(storedArchivePath, isLoaderPackage);
        if (isLoaderPackage && Directory.Exists(workDirectory))
            Directory.Delete(workDirectory, recursive: true);
        if (!reuseExtractedDirectory)
            Directory.CreateDirectory(workDirectory);
        if (Path.GetExtension(archivePath).Equals(".pck", StringComparison.OrdinalIgnoreCase))
        {
            return new ModImportResult
            {
                ModId = modId,
                Name = modName,
                ArchivePath = storedArchivePath,
                ArchiveSize = new FileInfo(archivePath).Length,
                Format = "PCK",
                ModType = "Pakiet Godot PCK",
                Status = "NIEZAINSTALOWANY",
                CopiedFiles = [],
                BackupFiles = [],
                Identity = await ModIdentityAnalyzer.AnalyzeAsync(
                    game,
                    modId,
                    storedArchivePath,
                    workDirectory,
                    cancellationToken,
                    knownArchiveSha256: archiveScan.Sha256),
                ArchiveScan = archiveScan,
                ExtractedScan = folderScan,
                StagedWorkDirectory = stageUpdateWorkDirectory ? workDirectory : null
            };
        }

        var reusedExtractedWork = false;
        if (extractToWorkDirectory)
        {
            if (reuseExtractedDirectory)
            {
                if (Directory.Exists(workDirectory))
                    throw new IOException("Katalog pracy moda już istnieje; nie zastąpiono jego zawartości.");

                Directory.Move(extractedDirectory.DirectoryPath, workDirectory);
                var movedWorkHash = await RelayShieldService.CalculateTargetHashAsync(
                    workDirectory,
                    cancellationToken);
                if (!string.Equals(
                    movedWorkHash,
                    folderScan.Sha256,
                    StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(workDirectory, recursive: true);
                    throw new IOException("Rozpakowana zawartość zmieniła się po skanowaniu SHIELD.");
                }

                reusedExtractedWork = true;
            }
            else
            {
                await ExtractArchiveAsync(archivePath, workDirectory, cancellationToken);
                await ExtractNestedArchivesAsync(workDirectory, cancellationToken);
            }
        }

        if (!reusedExtractedWork)
        {
            folderScan = await _relayShield.ScanAsync(workDirectory, cancellationToken, gameId, modId);
            if (!IsConfirmedClean(folderScan))
            {
                if (IsThreatOutcome(folderScan))
                {
                    throw new RelayShieldThreatException(
                        BuildShieldBlockMessage("ostateczną zawartość katalogu pracy", folderScan),
                        folderScan,
                        modName);
                }
                throw new InvalidOperationException(
                    BuildShieldBlockMessage("ostateczną zawartość katalogu pracy", folderScan));
            }
        }

        var supportedExtensions = new[] { ".pak", ".ucas", ".utoc", ".sig" };
        var modFiles = Directory.Exists(workDirectory)
            ? Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories)
                .Where(path => supportedExtensions.Contains(
                    Path.GetExtension(path),
                    StringComparer.OrdinalIgnoreCase))
                .ToArray()
            : [];

        var godotManifest = godotArchiveMetadata.ManifestPath;
        if (string.IsNullOrWhiteSpace(godotManifest))
            godotManifest = FindGodotManifest(workDirectory);
        var hasModsUnpacked = godotArchiveMetadata.HasModsUnpacked
            || (Directory.Exists(workDirectory)
                && Directory.EnumerateDirectories(workDirectory, "mods-unpacked", SearchOption.AllDirectories).Any());
        var unityManifest = UnityModManifestInspector.Inspect(workDirectory);
        var bepInEx = BepInExInspector.InspectModDirectory(workDirectory, unityManifest);
        var melonLoader = MelonLoaderInspector.InspectModDirectory(workDirectory, unityManifest);
        var unityRecognition = bepInEx.IsMod || melonLoader.IsMod
            ? await RecognizeUnityModAsync(
                game,
                installPath,
                unityManifest,
                bepInEx,
                melonLoader,
                cancellationToken)
            : null;
        var modType = bepInEx.IsMod
            ? bepInEx.ModType
            : melonLoader.IsMod
                ? melonLoader.ModType
            : !string.IsNullOrWhiteSpace(godotManifest)
            ? (IsGodotModLoaderManifest(godotManifest) ? "Godot Mod Loader" : "Mod Godot")
            : hasModsUnpacked
                ? "Struktura mods-unpacked"
                : modFiles.Any(path => path.EndsWith(".ucas", StringComparison.OrdinalIgnoreCase)
                                          && modFiles.Any(p => p.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase)))
            ? "IoStore Mod"
            : modFiles.Any(path => path.EndsWith(".pak", StringComparison.OrdinalIgnoreCase))
                ? "Standardowy mod UE"
                : modFiles.Any(path => path.EndsWith(".sig", StringComparison.OrdinalIgnoreCase))
                    ? "Podpis pakietu"
                    : "Nierozpoznany";

        var format = Path.GetExtension(archiveName).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(format))
            format = "Nieznany";

        var compatibilityMessage = bepInEx.IsMod && melonLoader.IsMod
            ? "Archiwum zawiera jednocześnie komponenty BepInEx i MelonLoader; Relay nie wdroży pakietu."
            : bepInEx.IsMod
                ? DescribeBepInExCompatibility(
                    bepInEx,
                    BepInExInspector.DetectInstallation(installPath, game.ExecutablePath))
                : melonLoader.IsMod
                    ? MelonLoaderInspector.GetCompatibilityError(
                        melonLoader,
                        MelonLoaderInspector.DetectInstallation(installPath, game.ExecutablePath))
                    : null;
        var recognitionMessage = GetUnityRecognitionMessage(unityRecognition, game);
        if (recognitionMessage is not null)
        {
            compatibilityMessage = string.IsNullOrWhiteSpace(compatibilityMessage)
                ? recognitionMessage
                : $"{compatibilityMessage}{Environment.NewLine}{recognitionMessage}";
        }

        return new ModImportResult
        {
            ModId = modId,
            Name = modName,
            ArchivePath = storedArchivePath,
            ArchiveSize = new FileInfo(archivePath).Length,
            Format = format,
            ModType = modType,
            Status = "NIEZAINSTALOWANY",
            CopiedFiles = [],
            BackupFiles = [],
            Identity = await ModIdentityAnalyzer.AnalyzeAsync(
                game,
                modId,
                storedArchivePath,
                workDirectory,
                cancellationToken,
                godotManifest,
                knownArchiveSha256: archiveScan.Sha256),
            CompatibilityMessage = compatibilityMessage,
            UnityRecognition = unityRecognition,
            ArchiveScan = archiveScan,
            ExtractedScan = folderScan,
            StagedWorkDirectory = stageUpdateWorkDirectory ? workDirectory : null
        };
    }

    public Task<ModImportResult> InstallAsync(
        Mod mod,
        string installPath,
        string? targetDirectory = null,
        CancellationToken cancellationToken = default) =>
        DiagnosticsPerformanceTracker.MeasureAsync(
            _diagnostics,
            _logger,
            "STORAGE & DEPLOYMENT",
            "Install",
            null,
            () => InstallInternalAsync(mod, installPath, targetDirectory, null, null, cancellationToken),
            cancellationToken,
            gameIdOverride: mod.GameId);

    public Task<ModImportResult> InstallAndVerifyAsync(
        Mod mod,
        string installPath,
        Func<CancellationToken, Task> verifyBeforeCommit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verifyBeforeCommit);
        return DiagnosticsPerformanceTracker.MeasureAsync(
            _diagnostics,
            _logger,
            "STORAGE & DEPLOYMENT",
            "InstallAndVerify",
            null,
            () => InstallInternalAsync(
                mod,
                installPath,
                null,
                null,
                verifyBeforeCommit,
                cancellationToken),
            cancellationToken,
            gameIdOverride: mod.GameId);
    }

    public Task<ModImportResult> InstallManagedLoaderAsync(
        Mod mod,
        string installPath,
        IReadOnlyCollection<string> confirmedExistingFiles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirmedExistingFiles);
        if (!IsManagedLoaderMod(mod))
            throw new ArgumentException("Only Relay-managed loader records use this install path.", nameof(mod));
        return DiagnosticsPerformanceTracker.MeasureAsync(
            _diagnostics,
            _logger,
            "STORAGE & DEPLOYMENT",
            "ManagedLoaderInstall",
            null,
            () => InstallInternalAsync(
                mod,
                installPath,
                null,
                confirmedExistingFiles,
                null,
                cancellationToken),
            cancellationToken,
            gameIdOverride: mod.GameId);
    }

    private async Task<ModImportResult> InstallInternalAsync(
        Mod mod,
        string installPath,
        string? targetDirectory,
        IReadOnlyCollection<string>? confirmedExistingFiles,
        Func<CancellationToken, Task>? verifyBeforeCommit,
        CancellationToken cancellationToken)
    {
        using var operation = _gameOperations?.BeginOperation(mod.GameId);
        if (string.IsNullOrWhiteSpace(mod.ArchivePath) || !File.Exists(mod.ArchivePath))
        {
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = mod.ArchivePath ?? string.Empty,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "BŁĄD",
                ErrorMessage = "Nie znaleziono archiwum moda w bibliotece Relay.",
                CopiedFiles = [],
                BackupFiles = []
            };
        }

        var game = await ResolveGameAsync(mod.GameId, installPath, cancellationToken);
        if (_connectService is not null
            && await _connectService.GetConfirmedGameMismatchAsync(game, mod, cancellationToken) is { } mismatch)
        {
            await _logger.WriteAsync("WARNING", mismatch, cancellationToken);
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = mod.ArchivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "BŁĄD",
                ErrorMessage = mismatch,
                CopiedFiles = [],
                BackupFiles = []
            };
        }
        await _gameBackups.EnsureGameFolderAsync(game, cancellationToken);
        var transactionId = await BeginInstallTransactionAsync(mod, game, cancellationToken);
        try
        {
            var result = await InstallCoreAsync(
                mod,
                installPath,
                targetDirectory,
                game,
                transactionId,
                confirmedExistingFiles,
                cancellationToken);
            if (result.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            {
                if (verifyBeforeCommit is not null)
                    await verifyBeforeCommit(cancellationToken);

                if (_modRepository is not null && _installTransactionCommitter is null)
                    throw new InvalidOperationException(
                        "Atomic mod-state and install-journal commit is unavailable.");
                if (_installTransactionCommitter is not null)
                {
                    await _installTransactionCommitter.CommitInstallAsync(
                        transactionId,
                        mod.GameId,
                        mod.Id,
                        result,
                        cancellationToken);
                }
                else
                {
                    await SetInstallTransactionStateAsync(
                        transactionId,
                        "COMPLETED",
                        null,
                        cancellationToken);
                }
                return result;
            }

            var rollbackErrors = await RollBackInstallTransactionAsync(
                transactionId,
                CancellationToken.None);
            var rollbackCompleted = rollbackErrors.Count == 0;
            var failureMessage = result.ErrorMessage ?? "Instalacja nie została ukończona.";
            var transactionMessage = rollbackCompleted
                ? "Zmiany zostały cofnięte; poprzedni stan plików przywrócono."
                : "Przywracanie zostało zablokowane: " + string.Join("; ", rollbackErrors);
            await SetInstallTransactionStateAsync(
                transactionId,
                rollbackCompleted ? "ROLLED_BACK" : "RECOVERY_BLOCKED",
                $"{failureMessage} {transactionMessage}",
                CancellationToken.None);
            return result with
            {
                ErrorMessage = $"{failureMessage} {transactionMessage}",
                RollbackCompleted = rollbackCompleted
            };
        }
        catch (Exception installException)
        {
            IReadOnlyList<string> rollbackErrors;
            try
            {
                rollbackErrors = await RollBackInstallTransactionAsync(
                    transactionId,
                    CancellationToken.None);
            }
            catch (Exception rollbackException)
            {
                rollbackErrors = [$"Rollback przerwany: {rollbackException.Message}"];
            }

            var rollbackCompleted = rollbackErrors.Count == 0;
            var failureReason = installException is AggregateException aggregate
                ? string.Join("; ", aggregate.Flatten().InnerExceptions.Select(item => item.Message))
                : installException.Message;
            var rollbackFailure = rollbackCompleted
                ? null
                : string.Join("; ", rollbackErrors);
            try
            {
                await SetInstallTransactionStateAsync(
                    transactionId,
                    rollbackCompleted ? "ROLLED_BACK" : "RECOVERY_BLOCKED",
                    $"Instalacja nie powiodła się: {failureReason}. {rollbackFailure}",
                    CancellationToken.None);
            }
            catch (Exception journalException)
            {
                rollbackCompleted = false;
                rollbackFailure = string.Join(
                    "; ",
                    new[] { rollbackFailure, $"Nie zapisano stanu rollbacku: {journalException.Message}" }
                        .Where(value => !string.IsNullOrWhiteSpace(value)));
            }

            if (installException is OperationCanceledException && rollbackCompleted)
                throw;

            throw new ModInstallationException(
                mod.Name,
                failureReason,
                rollbackCompleted,
                rollbackFailure,
                installException);
        }
    }

    private async Task<ModImportResult> InstallCoreAsync(
        Mod mod,
        string installPath,
        string? targetDirectory,
        Game game,
        Guid transactionId,
        IReadOnlyCollection<string>? confirmedExistingFiles,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mod.ArchivePath))
            throw new InvalidOperationException("Brak ścieżki archiwum moda.");
        var archivePath = mod.ArchivePath;
        var modDirectory = Path.GetDirectoryName(archivePath)!;
        var isGodotMod = IsGodotMod(mod);
        var preservesGodotZip = isGodotMod
            && mod.Format.Equals("ZIP", StringComparison.OrdinalIgnoreCase)
            && (mod.ModType.Equals("Godot Mod Loader", StringComparison.OrdinalIgnoreCase)
                || mod.ModType.Equals("Mod Godot", StringComparison.OrdinalIgnoreCase)
                || mod.ModType.Equals("Struktura mods-unpacked", StringComparison.OrdinalIgnoreCase));
        if (preservesGodotZip)
        {
            if (mod.ModType.Equals("Godot Mod Loader", StringComparison.OrdinalIgnoreCase)
                && DetectGodotModLoader(installPath) == GodotModLoaderStatus.BrakPotwierdzenia)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = archivePath,
                    ArchiveSize = mod.ArchiveSize,
                    Format = mod.Format,
                    ModType = mod.ModType,
                    Status = "BŁĄD",
                    ErrorMessage = "Nie potwierdzono Mod Loadera. Zainstaluj lub wykryj WBUDOWANY/ZEWNĘTRZNY loader.",
                    CopiedFiles = [],
                    BackupFiles = []
                };
            }

            var godotTarget = NormalizeGodotTargetDirectory(
                string.IsNullOrWhiteSpace(targetDirectory)
                    ? FindGodotModDirectory(installPath)
                    : targetDirectory,
                installPath);
            var destination = Path.Combine(godotTarget, Path.GetFileName(archivePath));
            var zipCopiedFiles = new List<string>();
            var zipBackupFiles = new List<string>();
            var zipDeploymentFiles = new List<ModDeploymentFile>();
            await BackupAndCopyTransactionAsync(transactionId, mod, archivePath, destination, game, modDirectory,
                zipCopiedFiles, zipBackupFiles, zipDeploymentFiles, cancellationToken);
            var enrichedZipDeployments = await EnrichAndPersistDeploymentsAsync(
                mod, zipDeploymentFiles, cancellationToken);
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "AKTYWNY",
                CopiedFiles = zipCopiedFiles,
                BackupFiles = zipBackupFiles,
                DeploymentFiles = enrichedZipDeployments,
                DeploymentMethod = GetDeploymentMethod(enrichedZipDeployments)
            };
        }

        var workDirectory = GetWorkDirectory(archivePath, IsManagedLoaderMod(mod));
        if (!Directory.Exists(workDirectory))
            await ExtractArchiveAsync(archivePath, workDirectory, cancellationToken);
        await ExtractNestedArchivesAsync(workDirectory, cancellationToken);
        if (IsManagedLoaderMod(mod))
        {
            EnsureNoReparsePoints(modDirectory, workDirectory);
            using var scanFiles = new FileHandleLease();
            scanFiles.Add(PinFileParent(Path.Combine(workDirectory, ".relay-scan")));
            var lockedPaths = new HashSet<string>(StringComparer.Ordinal);
            var pinnedDirectories = new HashSet<string>(StringComparer.Ordinal) { workDirectory };
            foreach (var path in RelayShieldService.EnumerateScanFiles(workDirectory, cancellationToken))
            {
                if (pinnedDirectories.Add(Path.GetDirectoryName(path)!))
                    scanFiles.Add(PinFileParent(path));
                EnsureNoReparsePoints(workDirectory, path);
                scanFiles.Add(File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                lockedPaths.Add(path);
            }

            var scan = await _relayShield.ScanAsync(workDirectory, cancellationToken, game.Id, mod.Id);
            if (!IsConfirmedClean(scan))
                throw new InvalidOperationException(BuildShieldBlockMessage("pakiecie loadera", scan));
            var approvedHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var workHash = await RelayShieldService.CalculateTargetHashAsync(workDirectory, cancellationToken, approvedHashes);
            if (!lockedPaths.SetEquals(approvedHashes.Keys)
                || !string.Equals(workHash, scan.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Pakiet loadera zmienił się po skanowaniu SHIELD.");
            if (approvedHashes.Count == 0)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = archivePath,
                    ArchiveSize = mod.ArchiveSize,
                    Format = mod.Format,
                    ModType = mod.ModType,
                    Status = "BŁĄD",
                    ErrorMessage = "Pakiet oficjalnego loadera nie zawiera plików do wdrożenia.",
                    CopiedFiles = [],
                    BackupFiles = []
                };
            }

            var root = Path.GetFullPath(installPath);
            var destinations = approvedHashes.Select(item =>
            {
                var source = item.Key;
                var relative = Path.GetRelativePath(workDirectory, source);
                var destination = Path.GetFullPath(Path.Combine(root, relative));
                if (!TryGetRelativeGamePath(root, destination, out _))
                    throw new InvalidDataException("Pakiet loadera zawiera ścieżkę poza folderem gry.");
                EnsureNoReparsePoints(root, destination);
                return (Source: source, Destination: destination, ScanHash: item.Value);
            }).ToArray();
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var newPaths = destinations.Select(item => item.Destination).ToHashSet(pathComparer);
            var previousDeployments = await LoadRegistryAsync(mod, cancellationToken);
            var retiredPaths = previousDeployments.Where(file => !newPaths.Contains(file.DestinationPath)).ToArray();
            foreach (var retired in retiredPaths)
            {
                EnsureNoReparsePoints(root, retired.DestinationPath);
                if (!retired.Method.Equals("UNCHANGED", StringComparison.OrdinalIgnoreCase)
                    && Path.Exists(retired.DestinationPath))
                {
                    throw new InvalidOperationException(
                        "Aktualizacja wycofuje plik wdrożony przez Relay. Najpierw wycofaj poprzednie wdrożenie.");
                }
            }
            var allowedReplacements = new HashSet<string>(
                (confirmedExistingFiles ?? []).Select(Path.GetFullPath),
                pathComparer);
            var conflicts = new List<string>();
            foreach (var item in destinations)
            {
                if (File.Exists(item.Destination)
                    && !await FilesAreSameAsync(item.Source, item.Destination, cancellationToken)
                    && !allowedReplacements.Contains(item.Destination))
                {
                    conflicts.Add(item.Destination);
                }
            }

            if (conflicts.Count > 0)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = archivePath,
                    ArchiveSize = mod.ArchiveSize,
                    Format = mod.Format,
                    ModType = mod.ModType,
                    Status = "BŁĄD",
                    ErrorMessage = "Wymagane jest osobne potwierdzenie zastąpienia istniejących plików loadera.",
                    RequiresFileReplacementConfirmation = true,
                    ExistingFiles = conflicts,
                    CopiedFiles = [],
                    BackupFiles = []
                };
            }

            var copiedLoaderFiles = new List<string>();
            var backupLoaderFiles = new List<string>();
            var loaderDeployments = new List<ModDeploymentFile>();
            foreach (var item in destinations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await BackupAndCopyTransactionAsync(
                    transactionId,
                    mod,
                    item.Source,
                    item.Destination,
                    game,
                    modDirectory,
                    copiedLoaderFiles,
                    backupLoaderFiles,
                    loaderDeployments,
                    cancellationToken,
                    item.ScanHash);
            }

            var enrichedLoaderDeployments = await EnrichAndPersistDeploymentsAsync(
                mod,
                loaderDeployments,
                cancellationToken,
                retiredPaths);
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "AKTYWNY",
                CopiedFiles = copiedLoaderFiles,
                BackupFiles = backupLoaderFiles,
                DeploymentFiles = enrichedLoaderDeployments,
                DeploymentMethod = GetDeploymentMethod(enrichedLoaderDeployments)
            };
        }

        var unityManifest = UnityModManifestInspector.Inspect(workDirectory);
        var bepInEx = BepInExInspector.InspectModDirectory(workDirectory, unityManifest);
        var melonLoader = MelonLoaderInspector.InspectModDirectory(workDirectory, unityManifest);
        if ((bepInEx.IsMod || melonLoader.IsMod)
            && unityManifest.Game is not null
            && !UnityModManifestInspector.IsTargetGame(unityManifest.Game, game))
        {
            var message =
                $"Manifest moda wskazuje grę „{unityManifest.Game}”, a wybrano „{game.Name}”.";
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "BŁĄD",
                ErrorMessage = message,
                CompatibilityMessage = message,
                CopiedFiles = [],
                BackupFiles = []
            };
        }
        if (bepInEx.IsMod && melonLoader.IsMod)
        {
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "BŁĄD",
                ErrorMessage = "Archiwum zawiera jednocześnie komponenty BepInEx i MelonLoader; Relay nie wdroży pakietu.",
                CopiedFiles = [],
                BackupFiles = []
            };
        }
        if (bepInEx.IsMod)
        {
            var gameCompatibilityError = await GetUnityGameCompatibilityErrorAsync(
                game,
                bepInEx.Runtime,
                bepInEx.Architecture,
                cancellationToken);
            if (gameCompatibilityError is not null)
                return UnityCompatibilityFailure(mod, archivePath, gameCompatibilityError);

            var installation = BepInExInspector.DetectInstallation(installPath, game.ExecutablePath);
            var compatibilityError = BepInExInspector.GetCompatibilityError(bepInEx, installation);
            if (compatibilityError is not null)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = archivePath,
                    ArchiveSize = mod.ArchiveSize,
                    Format = mod.Format,
                    ModType = bepInEx.ModType,
                    Status = "BŁĄD",
                    ErrorMessage = compatibilityError,
                    CompatibilityMessage = compatibilityError,
                    CopiedFiles = [],
                    BackupFiles = []
                };
            }

            var copiedBepInExFiles = new List<string>();
            var backupBepInExFiles = new List<string>();
            var bepInExDeployments = new List<ModDeploymentFile>();
            foreach (var file in bepInEx.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(
                    Path.GetFullPath(installPath),
                    file.DestinationRelativePath);
                await BackupAndCopyTransactionAsync(
                    transactionId,
                    mod,
                    file.SourcePath,
                    destination,
                    game,
                    modDirectory,
                    copiedBepInExFiles,
                    backupBepInExFiles,
                    bepInExDeployments,
                    cancellationToken);
            }

            var enrichedBepInExDeployments = await EnrichAndPersistDeploymentsAsync(
                mod,
                bepInExDeployments,
                cancellationToken);
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = bepInEx.ModType,
                Status = "AKTYWNY",
                CopiedFiles = copiedBepInExFiles,
                BackupFiles = backupBepInExFiles,
                DeploymentFiles = enrichedBepInExDeployments,
                DeploymentMethod = GetDeploymentMethod(enrichedBepInExDeployments),
                CompatibilityMessage = DescribeBepInExCompatibility(bepInEx, installation)
            };
        }
        if (melonLoader.IsMod)
        {
            var gameCompatibilityError = await GetUnityGameCompatibilityErrorAsync(
                game,
                melonLoader.Runtime,
                melonLoader.Architecture,
                cancellationToken);
            if (gameCompatibilityError is not null)
                return UnityCompatibilityFailure(mod, archivePath, gameCompatibilityError);

            var installation = MelonLoaderInspector.DetectInstallation(
                installPath,
                game.ExecutablePath);
            var compatibilityError = MelonLoaderInspector.GetCompatibilityError(
                melonLoader,
                installation);
            if (compatibilityError is not null)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = archivePath,
                    ArchiveSize = mod.ArchiveSize,
                    Format = mod.Format,
                    ModType = melonLoader.ModType,
                    Status = "BŁĄD",
                    ErrorMessage = compatibilityError,
                    CompatibilityMessage = compatibilityError,
                    CopiedFiles = [],
                    BackupFiles = []
                };
            }

            var copiedMelonFiles = new List<string>();
            var backupMelonFiles = new List<string>();
            var melonDeployments = new List<ModDeploymentFile>();
            foreach (var file in melonLoader.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.GetFullPath(Path.Combine(
                    installPath,
                    file.DestinationRelativePath));
                if (!TryGetRelativeGamePath(installPath, destination, out _))
                    throw new InvalidDataException("Ścieżka moda MelonLoader znajduje się poza folderem gry.");
                await BackupAndCopyTransactionAsync(
                    transactionId,
                    mod,
                    file.SourcePath,
                    destination,
                    game,
                    modDirectory,
                    copiedMelonFiles,
                    backupMelonFiles,
                    melonDeployments,
                    cancellationToken);
            }

            var enrichedMelonDeployments = await EnrichAndPersistDeploymentsAsync(
                mod,
                melonDeployments,
                cancellationToken);
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = melonLoader.ModType,
                Status = "AKTYWNY",
                CopiedFiles = copiedMelonFiles,
                BackupFiles = backupMelonFiles,
                DeploymentFiles = enrichedMelonDeployments,
                DeploymentMethod = GetDeploymentMethod(enrichedMelonDeployments)
            };
        }
        if (bepInEx.IsFrameworkPackage)
        {
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = bepInEx.ModType,
                Status = "BŁĄD",
                ErrorMessage = "Archiwum zawiera pliki platformy BepInEx, a nie mod. Relay nie instaluje ani nie pobiera platformy automatycznie.",
                CopiedFiles = [],
                BackupFiles = []
            };
        }

        if (isGodotMod)
        {
            if (mod.ModType.Equals("Godot Mod Loader", StringComparison.OrdinalIgnoreCase)
                && DetectGodotModLoader(installPath) == GodotModLoaderStatus.BrakPotwierdzenia)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = archivePath,
                    ArchiveSize = mod.ArchiveSize,
                    Format = mod.Format,
                    ModType = mod.ModType,
                    Status = "BŁĄD",
                    ErrorMessage = "Brak Godot Mod Loadera. Zainstaluj Mod Loader przed tym modem.",
                    CopiedFiles = [],
                    BackupFiles = []
                };
            }

            var godotTarget = NormalizeGodotTargetDirectory(
                string.IsNullOrWhiteSpace(targetDirectory)
                    ? FindGodotModDirectory(installPath)
                    : targetDirectory,
                installPath);
            var godotCopiedFiles = new List<string>();
            var godotBackupFiles = new List<string>();
            var godotDeploymentFiles = new List<ModDeploymentFile>();

            if (mod.Format.Equals("PCK", StringComparison.OrdinalIgnoreCase))
            {
                var destination = ResolveGodotPckDestination(godotTarget, archivePath);
                await BackupAndCopyTransactionAsync(transactionId, mod, archivePath, destination, game, modDirectory, godotCopiedFiles, godotBackupFiles, godotDeploymentFiles, cancellationToken);
            }
            else
            {
                var pckSources = Directory.Exists(workDirectory)
                    ? Directory.EnumerateFiles(workDirectory, "*.pck", SearchOption.AllDirectories).ToArray()
                    : [];
                foreach (var source in pckSources)
                {
                    var destination = ResolveGodotPckDestination(godotTarget, source);
                    await BackupAndCopyTransactionAsync(transactionId, mod, source, destination, game, modDirectory, godotCopiedFiles, godotBackupFiles, godotDeploymentFiles, cancellationToken);
                }

                var manifest = FindGodotManifest(workDirectory);
                var modFolder = manifest is not null
                    ? Path.GetDirectoryName(manifest)
                    : Directory.EnumerateDirectories(workDirectory, "mods-unpacked", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(modFolder))
                {
                    await CopyGodotModFolderAsync(transactionId, modFolder, godotTarget, mod.Name, mod, game, modDirectory,
                        godotCopiedFiles, godotBackupFiles, godotDeploymentFiles, cancellationToken);
                }
            }

            if (godotCopiedFiles.Count == 0)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = archivePath,
                    ArchiveSize = mod.ArchiveSize,
                    Format = mod.Format,
                    ModType = mod.ModType,
                    Status = "BŁĄD",
                    ErrorMessage = "Nie znaleziono PCK ani zweryfikowanej struktury moda Godot.",
                    CopiedFiles = [],
                    BackupFiles = []
                };
            }

            var enrichedGodotDeployments = await EnrichAndPersistDeploymentsAsync(
                mod, godotDeploymentFiles, cancellationToken);
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "AKTYWNY",
                CopiedFiles = godotCopiedFiles,
                BackupFiles = godotBackupFiles,
                DeploymentFiles = enrichedGodotDeployments,
                DeploymentMethod = GetDeploymentMethod(enrichedGodotDeployments)
            };
        }

        var sources = Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories)
            .Where(IsUnrealDeploymentFile)
            .ToArray();
        if (sources.Length == 0)
        {
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = archivePath,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "BŁĄD",
                ErrorMessage = "Archiwum nie zawiera plików PAK, UCAS, UTOC ani SIG.",
                CopiedFiles = [],
                BackupFiles = []
            };
        }

        var resolvedTarget = NormalizeTargetDirectory(
            string.IsNullOrWhiteSpace(targetDirectory)
                ? FindPakDirectory(installPath)
                : targetDirectory);
        var copiedFiles = new List<string>();
        var backupFiles = new List<string>();
        var deploymentFiles = new List<ModDeploymentFile>();
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.Combine(resolvedTarget, Path.GetFileName(source));
            await BackupAndCopyTransactionAsync(transactionId, mod, source, destination, game, modDirectory,
                copiedFiles, backupFiles, deploymentFiles, cancellationToken);
        }

        var enrichedDeployments = await EnrichAndPersistDeploymentsAsync(
            mod, deploymentFiles, cancellationToken);
        return new ModImportResult
        {
            Name = mod.Name,
            ArchivePath = archivePath,
            ArchiveSize = mod.ArchiveSize,
            Format = mod.Format,
            ModType = mod.ModType,
            Status = "AKTYWNY",
            CopiedFiles = copiedFiles,
            BackupFiles = backupFiles,
            DeploymentFiles = enrichedDeployments,
            DeploymentMethod = GetDeploymentMethod(enrichedDeployments)
        };
    }

    private async Task<Game> ResolveGameAsync(
        Guid gameId,
        string installPath,
        CancellationToken cancellationToken)
    {
        var fullInstallPath = Path.GetFullPath(installPath);
        if (_gameRepository is not null)
        {
            var storedGame = (await _gameRepository.GetAllAsync(cancellationToken))
                .FirstOrDefault(game => game.Id == gameId);
            if (storedGame is not null)
            {
                if (!Path.GetFullPath(storedGame.InstallPath).Equals(
                        fullInstallPath,
                        OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "Ścieżka instalacji nie odpowiada grze zapisanej w bibliotece.");
                }

                return storedGame;
            }
        }

        var gameName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullInstallPath));
        return new Game
        {
            Id = gameId,
            Name = string.IsNullOrWhiteSpace(gameName) ? "Game" : gameName,
            InstallPath = fullInstallPath
        };
    }

    public async Task<ModVerificationResult> VerifyAsync(
        Mod mod,
        string installPath,
        CancellationToken cancellationToken = default)
    {
        using var operation = _gameOperations?.BeginOperation(mod.GameId);
        var repaired = new List<string>();
        try
        {
            if (_modRepository is not null
                && !ModIdentityAnalyzer.IsCurrent(mod.Identity, mod)
                && !string.IsNullOrWhiteSpace(mod.ArchivePath)
                && File.Exists(mod.ArchivePath))
            {
                var game = await ResolveGameAsync(mod.GameId, installPath, cancellationToken);
                var identity = await AnalyzeIdentityAsync(game, mod, cancellationToken);
                mod = mod with { Identity = identity };
                await _modRepository.UpsertAsync(mod, cancellationToken);
            }

            if (mod.ModType.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase)
                && mod.ArchivePath is not null)
            {
                var workDirectory = Path.Combine(Path.GetDirectoryName(mod.ArchivePath)!, "_work");
                var bepInEx = BepInExInspector.InspectModDirectory(workDirectory);
                var game = await ResolveGameAsync(mod.GameId, installPath, cancellationToken);
                var installation = BepInExInspector.DetectInstallation(
                    installPath,
                    game.ExecutablePath);
                var compatibilityError = BepInExInspector.GetCompatibilityError(bepInEx, installation);
                if (compatibilityError is not null)
                {
                    return new ModVerificationResult
                    {
                        IsHealthy = false,
                        ErrorMessage = compatibilityError,
                        RepairedPaths = repaired
                    };
                }
            }

            if (mod.ModType.StartsWith("MelonLoader", StringComparison.OrdinalIgnoreCase)
                && mod.ArchivePath is not null)
            {
                var workDirectory = GetWorkDirectory(mod.ArchivePath, false);
                var melonLoader = MelonLoaderInspector.InspectModDirectory(workDirectory);
                var game = await ResolveGameAsync(mod.GameId, installPath, cancellationToken);
                var compatibilityError = MelonLoaderInspector.GetCompatibilityError(
                    melonLoader,
                    MelonLoaderInspector.DetectInstallation(installPath, game.ExecutablePath));
                if (compatibilityError is not null)
                {
                    return new ModVerificationResult
                    {
                        IsHealthy = false,
                        ErrorMessage = compatibilityError,
                        RepairedPaths = repaired
                    };
                }
            }
            if (mod.ModType.StartsWith("Relay Managed Loader:", StringComparison.OrdinalIgnoreCase))
            {
                var game = await ResolveGameAsync(mod.GameId, installPath, cancellationToken);
                if (mod.ModType.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
                    && !BepInExInspector.DetectInstallation(installPath, game.ExecutablePath).IsInstalled)
                {
                    return new ModVerificationResult
                    {
                        IsHealthy = false,
                        ErrorMessage = "Wymagany zarządzany BepInEx nie jest kompletny w katalogu gry.",
                        RepairedPaths = repaired
                    };
                }
                if (mod.ModType.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase)
                    && !MelonLoaderInspector.DetectInstallation(installPath, game.ExecutablePath).IsInstalled)
                {
                    return new ModVerificationResult
                    {
                        IsHealthy = false,
                        ErrorMessage = "Wymagany zarządzany MelonLoader nie jest kompletny w katalogu gry.",
                        RepairedPaths = repaired
                    };
                }
            }

            var deploymentFiles = ParseDeploymentFiles(mod.DeploymentFilesJson).ToList();
            if (deploymentFiles.Count == 0)
            {
                foreach (var copied in ParseList(mod.CopiedFilesJson))
                    deploymentFiles.Add(new ModDeploymentFile
                    {
                        DestinationPath = copied,
                        Method = "UNKNOWN"
                    });
            }

            if (deploymentFiles.Count == 0)
            {
                return new ModVerificationResult
                {
                    IsHealthy = false,
                    ErrorMessage = "Brak zarejestrowanych plików wdrożenia.",
                    RepairedPaths = repaired
                };
            }

            var needsRepair = false;
            foreach (var deployed in deploymentFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(deployed.DestinationPath))
                {
                    needsRepair = true;
                    continue;
                }

                if (IsManagedLoaderMod(mod))
                {
                    var source = File.Exists(deployed.SourcePath)
                        ? deployed.SourcePath
                        : FindVerificationSource(mod, deployed.DestinationPath);
                    if (source is null
                        || !await FilesAreSameAsync(source, deployed.DestinationPath, cancellationToken))
                    {
                        return new ModVerificationResult
                        {
                            IsHealthy = false,
                            ErrorMessage = $"Zawartość zarządzanego loadera różni się od kopii Relay; plik pozostawiono bez zmian: {deployed.DestinationPath}",
                            RepairedPaths = repaired
                        };
                    }
                }

                if (string.Equals(deployed.Method, "HARDLINK", StringComparison.OrdinalIgnoreCase)
                    && !OperatingSystem.IsWindows())
                {
                    needsRepair = true;
                    continue;
                }
                if (string.Equals(deployed.Method, "HARDLINK", StringComparison.OrdinalIgnoreCase)
                    && mod.ArchivePath is not null)
                {
                    var archiveSource = FindVerificationSource(mod, deployed.DestinationPath);
                    if (archiveSource is not null &&
                        !AreHardlinks(archiveSource, deployed.DestinationPath))
                        needsRepair = true;
                    else if (archiveSource is null)
                        needsRepair = true;
                }
                if (string.Equals(deployed.Method, "COPY", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(deployed.Method, "SHARED", StringComparison.OrdinalIgnoreCase))
                {
                    var copySource = File.Exists(deployed.SourcePath)
                        ? deployed.SourcePath
                        : FindVerificationSource(mod, deployed.DestinationPath);
                    if (copySource is null ||
                        !await FilesAreSameAsync(copySource, deployed.DestinationPath, cancellationToken))
                        needsRepair = true;
                }
            }

            if (needsRepair)
            {
                var game = await ResolveGameAsync(mod.GameId, installPath, cancellationToken);
                if (await _runningGameDetector.IsRunningAsync(game, cancellationToken))
                    throw new InvalidOperationException("Zamknij grę przed ponownym wdrażaniem moda.");
                var shield = await _shieldResults.GetSummaryAsync(mod.GameId, [mod], cancellationToken);
                if (shield.Clean != 1)
                    throw new InvalidOperationException("Ponowne wdrożenie wymaga aktualnego, czystego wyniku SHIELD.");

                var install = await InstallAsync(mod, installPath, null, cancellationToken);
                if (!string.Equals(install.Status, "AKTYWNY", StringComparison.OrdinalIgnoreCase))
                {
                    return new ModVerificationResult
                    {
                        IsHealthy = false,
                        ErrorMessage = install.ErrorMessage ?? "Nie udało się odtworzyć wdrożenia moda.",
                        RepairedPaths = repaired
                    };
                }
                repaired.AddRange(install.CopiedFiles);
            }

            foreach (var deployed in deploymentFiles)
            {
                if (File.Exists(deployed.DestinationPath))
                    continue;
                return new ModVerificationResult
                {
                    IsHealthy = false,
                    ErrorMessage = $"Brak wdrożonego pliku: {deployed.DestinationPath}",
                    RepairedPaths = repaired
                };
            }

            return new ModVerificationResult
            {
                IsHealthy = true,
                ErrorMessage = null,
                RepairedPaths = repaired
            };
        }
        catch (Exception exception)
        {
            return new ModVerificationResult
            {
                IsHealthy = false,
                ErrorMessage = exception.Message,
                RepairedPaths = repaired
            };
        }
    }

    public async Task<ModIdentity> AnalyzeIdentityAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mod);
        if (game.Id != mod.GameId)
            throw new ArgumentException("Gra i mod muszą mieć zgodne identyfikatory.", nameof(game));

        var archivePath = mod.ArchivePath!;
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            throw new FileNotFoundException("Nie znaleziono archiwum moda do analizy tożsamości.", archivePath);

        var storedWorkDirectory = GetWorkDirectory(archivePath, IsManagedLoaderMod(mod));
        if (Directory.Exists(storedWorkDirectory)
            && (mod.Identity is null || ModIdentityAnalyzer.IsArchiveCurrent(mod.Identity, mod)))
        {
            return await ModIdentityAnalyzer.AnalyzeAsync(
                game,
                mod.Id,
                archivePath,
                storedWorkDirectory,
                cancellationToken,
                signatureDirectory: storedWorkDirectory,
                knownArchiveSha256: ModIdentityAnalyzer.IsArchiveCurrent(mod.Identity, mod)
                    ? mod.Identity?.ArchiveSha256
                    : null);
        }

        var workDirectory = Path.Combine(
            Path.GetTempPath(),
            "Relay",
            "Identity",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);
        try
        {
            if (Path.GetExtension(archivePath).Equals(".pck", StringComparison.OrdinalIgnoreCase))
            {
                var copiedPath = Path.Combine(workDirectory, Path.GetFileName(archivePath));
                await Task.Run(
                    () => File.Copy(archivePath, copiedPath, overwrite: false),
                    cancellationToken);
            }
            else
            {
                await ExtractArchiveAsync(archivePath, workDirectory, cancellationToken);
                await ExtractNestedArchivesAsync(workDirectory, cancellationToken);
            }

            return await ModIdentityAnalyzer.AnalyzeAsync(
                game,
                mod.Id,
                archivePath,
                workDirectory,
                cancellationToken,
                signatureDirectory: storedWorkDirectory);
        }
        finally
        {
            await TemporaryPathCleanup.DeleteDirectoryAsync(
                workDirectory,
                "mod identity analysis directory",
                _logger);
        }
    }

    public bool IsIdentityCurrent(Mod mod) =>
        ModIdentityAnalyzer.IsCurrent(mod.Identity, mod);

    public async Task<ModDeploymentVerificationResult> VerifyDeploymentStateAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<BackgroundVerificationIssue>();
        IReadOnlyList<ModDeploymentFile> registryEntries;
        try
        {
            registryEntries = await LoadRegistryByGameAsync(game.Id, cancellationToken);
        }
        catch (SqliteException exception)
        {
            registryEntries = [];
            issues.Add(CreateVerificationIssue(
                game,
                null,
                "DeploymentRegistryUnavailable",
                _paths.DatabasePath,
                $"Nie można odczytać rejestru wdrożeń: {exception.Message}"));
        }

        var modById = mods.ToDictionary(mod => mod.Id);
        var recordsByMod = registryEntries
            .GroupBy(entry => entry.ModId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ModDeploymentFile>)group.ToList());
        var activePaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var requiredBackupPaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var mod in mods.Where(mod =>
                     mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mod.ModType.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase)
                && mod.ArchivePath is not null)
            {
                var workDirectory = Path.Combine(Path.GetDirectoryName(mod.ArchivePath)!, "_work");
                var bepInEx = BepInExInspector.InspectModDirectory(workDirectory);
                var compatibilityError = BepInExInspector.GetCompatibilityError(
                    bepInEx,
                    BepInExInspector.DetectInstallation(game.InstallPath, game.ExecutablePath));
                if (compatibilityError is not null)
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "BepInExIncompatible",
                        mod.ArchivePath,
                        compatibilityError));
                }
            }
            if (mod.ModType.StartsWith("Relay Managed Loader: BepInEx", StringComparison.OrdinalIgnoreCase))
            {
                var installation = BepInExInspector.DetectInstallation(
                    game.InstallPath,
                    game.ExecutablePath);
                if (!installation.IsInstalled)
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "ManagedBepInExMissing",
                        mod.ArchivePath ?? game.InstallPath,
                        "Wymagany zarządzany BepInEx nie jest kompletny w katalogu gry."));
                }
            }
            if (mod.ModType.StartsWith("MelonLoader", StringComparison.OrdinalIgnoreCase)
                && mod.ArchivePath is not null)
            {
                var workDirectory = GetWorkDirectory(mod.ArchivePath, false);
                var melonLoader = MelonLoaderInspector.InspectModDirectory(workDirectory);
                var compatibilityError = MelonLoaderInspector.GetCompatibilityError(
                    melonLoader,
                    MelonLoaderInspector.DetectInstallation(game.InstallPath, game.ExecutablePath));
                if (compatibilityError is not null)
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "MelonLoaderIncompatible",
                        mod.ArchivePath,
                        compatibilityError));
                }
            }
            if (mod.ModType.StartsWith("Relay Managed Loader: MelonLoader", StringComparison.OrdinalIgnoreCase))
            {
                var installation = MelonLoaderInspector.DetectInstallation(
                    game.InstallPath,
                    game.ExecutablePath);
                if (!installation.IsInstalled)
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "ManagedMelonLoaderMissing",
                        mod.ArchivePath ?? game.InstallPath,
                        "Wymagany zarządzany MelonLoader nie jest kompletny w katalogu gry."));
                }
            }
            var records = recordsByMod.TryGetValue(mod.Id, out var storedRecords)
                ? storedRecords
                : ParseDeploymentFiles(mod.DeploymentFilesJson);
            if (!recordsByMod.ContainsKey(mod.Id))
            {
                issues.Add(CreateVerificationIssue(
                    game,
                    mod,
                    "ActiveModMissingFromRegistry",
                    mod.ArchivePath ?? string.Empty,
                    "Aktywny mod nie ma wpisu w rejestrze wdrożeń."));
            }

            if (records.Count == 0)
            {
                records = ParseList(mod.CopiedFilesJson)
                    .Select(path => new ModDeploymentFile
                    {
                        GameId = mod.GameId,
                        ModId = mod.Id,
                        DestinationPath = path,
                        Method = "UNKNOWN"
                    })
                    .ToList();
            }

            if (records.Count == 0)
            {
                issues.Add(CreateVerificationIssue(
                    game,
                    mod,
                    "ActiveModHasNoFiles",
                    mod.ArchivePath ?? string.Empty,
                    "Aktywny mod nie ma zarejestrowanych plików wdrożenia."));
                continue;
            }

            var modBackupPaths = ParseList(mod.BackupFilesJson);
            foreach (var deployment in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(deployment.DestinationPath))
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "DeploymentPathMissing",
                        string.Empty,
                        "Wpis wdrożenia nie zawiera ścieżki docelowej."));
                    continue;
                }

                string destination;
                try
                {
                    destination = Path.GetFullPath(deployment.DestinationPath);
                }
                catch (Exception exception) when (
                    exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "DeploymentPathInvalid",
                        deployment.DestinationPath,
                        $"Ścieżka wdrożenia jest nieprawidłowa: {exception.Message}"));
                    continue;
                }
                activePaths.Add(destination);
                try
                {
                    if (!TryGetRelativeGamePath(game.InstallPath, destination, out _))
                    {
                        issues.Add(CreateVerificationIssue(
                            game,
                            mod,
                            "DeploymentOutsideGame",
                            destination,
                            "Wdrożony plik znajduje się poza katalogiem gry."));
                        continue;
                    }
                }
                catch (Exception exception) when (
                    exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "DeploymentPathInvalid",
                        deployment.DestinationPath,
                        $"Ścieżka wdrożenia nie może być sprawdzona: {exception.Message}"));
                    continue;
                }

                try
                {
                    issues.AddRange(await VerifyDeploymentFileAsync(
                        game,
                        mod,
                        deployment,
                        cancellationToken));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException
                        or ArgumentException or NotSupportedException or System.Security.SecurityException)
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "DeploymentFileUnreadable",
                        destination,
                        $"Nie można zweryfikować pliku wdrożenia: {exception.Message}"));
                }

                var stableBackupPath = GetStableModBackupPath(
                    Path.GetDirectoryName(mod.ArchivePath) ?? string.Empty,
                    destination);
                if (modBackupPaths.Any(path => PathsEqual(path, stableBackupPath))
                    || modBackupPaths.Any(path => Path.GetFileName(path).Equals(
                        Path.GetFileName(destination),
                        StringComparison.OrdinalIgnoreCase)))
                {
                    requiredBackupPaths.Add(destination);
                }
            }
        }

        foreach (var registryEntry in registryEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasOwningMod = modById.TryGetValue(registryEntry.ModId, out var owner);
            var isActive = hasOwningMod
                && owner!.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase);
            if (!hasOwningMod)
            {
                issues.Add(CreateVerificationIssue(
                    game,
                    null,
                    "OrphanDeploymentRegistryEntry",
                    registryEntry.DestinationPath,
                    $"Rejestr zawiera wdrożenie moda {registryEntry.ModId} nieobecnego w bibliotece.")
                    with { ModId = registryEntry.ModId });
            }
            else if (!isActive)
            {
                issues.Add(CreateVerificationIssue(
                    game,
                    owner,
                    "DisabledModInRegistry",
                    registryEntry.DestinationPath,
                    "Wyłączony mod nadal ma wpis w rejestrze wdrożeń."));
            }

            string registeredPath;
            try
            {
                registeredPath = Path.GetFullPath(registryEntry.DestinationPath);
            }
            catch (Exception exception) when (
                exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                issues.Add(CreateVerificationIssue(
                    game,
                    owner,
                    "DeploymentPathInvalid",
                    registryEntry.DestinationPath,
                    $"Ścieżka wdrożenia w rejestrze jest nieprawidłowa: {exception.Message}"));
                continue;
            }
            if (hasOwningMod
                && !isActive
                && !activePaths.Contains(registeredPath)
                && File.Exists(registeredPath))
            {
                issues.Add(CreateVerificationIssue(
                    game,
                    owner,
                    "DisabledModStillDeployed",
                    registeredPath,
                    "Plik wyłączonego moda nadal znajduje się w katalogu gry."));
            }
        }

        foreach (var mod in mods.Where(mod =>
                     !mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!recordsByMod.TryGetValue(mod.Id, out var records))
                continue;

            foreach (var deployment in records)
            {
                if (string.IsNullOrWhiteSpace(deployment.DestinationPath))
                    continue;
                string destination;
                try
                {
                    destination = Path.GetFullPath(deployment.DestinationPath);
                }
                catch (Exception exception) when (
                    exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "DeploymentPathInvalid",
                        deployment.DestinationPath,
                        $"Ścieżka wdrożenia jest nieprawidłowa: {exception.Message}"));
                    continue;
                }
                if (!activePaths.Contains(destination) && File.Exists(destination))
                {
                    issues.Add(CreateVerificationIssue(
                        game,
                        mod,
                        "DisabledModStillDeployed",
                        destination,
                        "Wyłączony mod pozostawił plik w katalogu gry."));
                }
            }
        }

        return new ModDeploymentVerificationResult
        {
            Issues = issues,
            RequiredBackupPaths = requiredBackupPaths.ToArray()
        };
    }

    public async Task<ModDeploymentRecoveryResult> RecoverOrphanedDeploymentAsync(
        Game game,
        Guid orphanModId,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        using var operation = _gameOperations?.BeginOperation(game.Id);
        if (_modRepository is null)
            return BlockedRecovery("Nie można potwierdzić, że mod nie występuje już w bibliotece.");
        if (!Directory.Exists(game.InstallPath))
            return BlockedRecovery("Folder instalacji gry jest niedostępny.");
        if (await _runningGameDetector.IsRunningAsync(game, cancellationToken))
            return BlockedRecovery("Gra jest uruchomiona. Zamknij ją i ponów odzyskiwanie.");

        var mods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
        if (mods.Any(mod => mod.Id == orphanModId))
            return BlockedRecovery("Mod nadal występuje w bibliotece; odśwież powiadomienie i użyj jego akcji wyłączania.");

        string fullDestination;
        try
        {
            fullDestination = Path.GetFullPath(destinationPath);
            if (!TryGetRelativeGamePath(game.InstallPath, fullDestination, out _))
                return BlockedRecovery("Ścieżka docelowa znajduje się poza folderem instalacji gry.");
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return BlockedRecovery($"Ścieżka docelowa jest nieprawidłowa: {exception.Message}");
        }

        var registry = await LoadRegistryByGameAsync(game.Id, cancellationToken);
        ModDeploymentFile[] matchingDeployments;
        try
        {
            matchingDeployments = registry
                .Where(entry =>
                    entry.ModId == orphanModId && PathsEqual(entry.DestinationPath, fullDestination))
                .ToArray();
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return BlockedRecovery($"Wpis zawiera nieprawidłową ścieżkę: {exception.Message}");
        }
        if (matchingDeployments.Length == 0)
        {
            return new ModDeploymentRecoveryResult
            {
                Completed = true,
                Description = "Wpis wdrożenia został już usunięty."
            };
        }
        var deployment = matchingDeployments[0];
        if (matchingDeployments.Skip(1).Any(entry =>
                entry.Size != deployment.Size
                || !entry.Method.Equals(deployment.Method, StringComparison.OrdinalIgnoreCase)
                || !entry.Sha256.Equals(deployment.Sha256, StringComparison.OrdinalIgnoreCase)))
        {
            return BlockedRecovery(
                "W rejestrze są sprzeczne wpisy dla tej samej ścieżki. Nie zmieniono pliku ani rejestru.");
        }

        if (!File.Exists(fullDestination))
        {
            await RemoveRegistryEntryAsync(deployment, cancellationToken);
            return CompletedRecovery("Plik nie istnieje; usunięto wyłącznie nieaktualny wpis wdrożenia.");
        }

        try
        {
            EnsureNoReparsePoints(game.InstallPath, fullDestination);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return BlockedRecovery($"Nie można bezpiecznie sprawdzić ścieżki: {exception.Message}");
        }

        var activeOwnerHasSamePath = mods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .Any(mod => registry.Any(entry =>
                entry.ModId == mod.Id && PathsEqualSafely(entry.DestinationPath, fullDestination)));
        if (activeOwnerHasSamePath)
        {
            await RemoveRegistryEntryAsync(deployment, cancellationToken);
            return CompletedRecovery(
                "Plik należy także do innego aktywnego moda; zachowano go i usunięto tylko osierocony wpis.");
        }

        if (deployment.Method.Equals("UNCHANGED", StringComparison.OrdinalIgnoreCase))
        {
            await RemoveRegistryEntryAsync(deployment, cancellationToken);
            return CompletedRecovery("Plik gry był niezmieniony; usunięto wyłącznie wpis wdrożenia.");
        }

        if (deployment.Sha256.Length != 64 || !deployment.Sha256.All(Uri.IsHexDigit))
            return BlockedRecovery("Wpis nie zawiera prawidłowego SHA-256 wdrożonego pliku.");

        var fileInfo = new FileInfo(fullDestination);
        var currentHash = await CalculateSha256Async(fullDestination, cancellationToken);

        GameBackupFile? backup;
        try
        {
            backup = await _gameBackups.GetVerifiedOriginalBackupAsync(
                game.Id,
                fullDestination,
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException
                or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return BlockedRecovery($"Nie można zweryfikować kopii oryginału: {exception.Message}");
        }

        if (backup is not null
            && currentHash.Equals(backup.Sha256, StringComparison.OrdinalIgnoreCase)
            && fileInfo.Length == backup.Size)
        {
            await RemoveRegistryEntryAsync(deployment, cancellationToken);
            return CompletedRecovery(
                "Oryginalny plik jest już przywrócony; usunięto pozostały wpis wdrożenia.");
        }

        if (fileInfo.Length != deployment.Size
            || !currentHash.Equals(deployment.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return BlockedRecovery(
                "Plik różni się od zarejestrowanej zawartości moda. Nie zmieniono pliku ani rejestru.");
        }
        if (backup is null)
        {
            return BlockedRecovery(
                "Nie znaleziono zweryfikowanej kopii oryginału. Plik i wpis wdrożenia pozostawiono bez zmian.");
        }

        try
        {
            EnsureNoReparsePoints(_paths.BackupsDirectory, backup.Path);
            await RestoreVerifiedBackupAsync(
                backup,
                fullDestination,
                game.InstallPath,
                deployment.Sha256,
                cancellationToken);
            await RemoveRegistryEntryAsync(deployment, cancellationToken);
            return CompletedRecovery("Przywrócono zweryfikowaną kopię oryginalnego pliku gry.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException
                or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return BlockedRecovery(
                $"Nie udało się bezpiecznie przywrócić pliku: {exception.Message} Plików nie zmieniono poza ewentualnym, już zweryfikowanym przywróceniem.");
        }
    }

    private async Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyDeploymentFileAsync(
        Game game,
        Mod mod,
        ModDeploymentFile deployment,
        CancellationToken cancellationToken)
    {
        var issues = new List<BackgroundVerificationIssue>();
        var destination = Path.GetFullPath(deployment.DestinationPath);
        if (!File.Exists(destination))
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "ActiveDeploymentMissing",
                destination,
                "Brakuje pliku wdrożonego przez aktywny mod."));
            return issues;
        }

        var source = string.IsNullOrWhiteSpace(deployment.SourcePath)
            ? FindVerificationSource(mod, destination)
            : deployment.SourcePath;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "ModStorageFileMissing",
                source ?? string.Empty,
                "Brakuje pliku źródłowego moda w magazynie."));
            return issues;
        }

        var method = deployment.Method;
        var isHardlink = string.Equals(method, "HARDLINK", StringComparison.OrdinalIgnoreCase);
        var isShared = string.Equals(method, "SHARED", StringComparison.OrdinalIgnoreCase);
        if (!isHardlink
            && !isShared
            && !string.Equals(method, "COPY", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(method, "UNCHANGED", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "DeploymentMethodUnknown",
                destination,
                $"Nie można zweryfikować metody wdrożenia „{method}”."));
            return issues;
        }

        if (isHardlink && !AreHardlinks(source, destination))
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "HardlinkInvalid",
                destination,
                "Plik docelowy nie jest już hardlinkiem do pliku źródłowego."));
        }

        var sourceInfo = new FileInfo(source);
        var destinationInfo = new FileInfo(destination);
        if (deployment.Size > 0 && destinationInfo.Length != deployment.Size)
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "DeploymentSizeMismatch",
                destination,
                "Rozmiar wdrożonego pliku różni się od rejestru."));
            return issues;
        }

        if (sourceInfo.Length != destinationInfo.Length)
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "DeploymentSizeMismatch",
                destination,
                "Plik wdrożony i plik źródłowy mają różne rozmiary."));
            return issues;
        }

        var expectedHash = deployment.Sha256 ?? string.Empty;
        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "DeploymentHashMissing",
                destination,
                "Rejestr wdrożenia nie zawiera SHA-256."));
        }

        string destinationHash;
        string sourceHash;
        try
        {
            destinationHash = await CalculateSha256Async(destination, cancellationToken);
            sourceHash = isHardlink
                ? destinationHash
                : await CalculateSha256Async(source, cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "DeploymentFileUnreadable",
                destination,
                $"Nie można odczytać pliku wdrożenia: {exception.Message}"));
            return issues;
        }

        var contentValid = destinationHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(expectedHash)
                || destinationHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase));
        if (!contentValid)
        {
            issues.Add(CreateVerificationIssue(
                game,
                mod,
                "DeploymentContentMismatch",
                destination,
                "Zawartość pliku wdrożonego nie odpowiada plikowi źródłowemu lub rejestrowi."));
        }
        return issues;
    }

    private Task<IReadOnlyList<ModDeploymentFile>> LoadRegistryByGameAsync(
        Guid gameId,
        CancellationToken cancellationToken) =>
        LoadRegistryByGameAsync(_paths, gameId, cancellationToken);

    internal static async Task<IReadOnlyList<ModDeploymentFile>> LoadRegistryByGameAsync(
        IAppDataPaths paths,
        Guid gameId,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt
            FROM DeploymentRegistry
            WHERE GameId = $gameId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var records = new List<ModDeploymentFile>();
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(new ModDeploymentFile
            {
                GameId = Guid.Parse(reader.GetString(0)),
                ModId = Guid.Parse(reader.GetString(1)),
                FileName = reader.GetString(2),
                SourcePath = reader.GetString(3),
                DestinationPath = reader.GetString(4),
                Method = reader.GetString(5),
                Sha256 = reader.GetString(6),
                Size = reader.GetInt64(7),
                DeployedAt = DateTimeOffset.Parse(reader.GetString(8))
            });
        }

        return records;
    }

    private async Task MarkSharedDeploymentOwnersAsync(
        IReadOnlyCollection<ModDeploymentFile> sharedOwners,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureRegistryTableAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction();
        foreach (var owner in sharedOwners)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE DeploymentRegistry
                SET Method = 'SHARED'
                WHERE GameId = $gameId AND ModId = $modId
                    AND DestinationPath = $destination AND Sha256 = $sha256;
                """;
            command.Parameters.AddWithValue("$gameId", owner.GameId.ToString("D"));
            command.Parameters.AddWithValue("$modId", owner.ModId.ToString("D"));
            command.Parameters.AddWithValue("$destination", owner.DestinationPath);
            command.Parameters.AddWithValue("$sha256", owner.Sha256);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static BackgroundVerificationIssue CreateVerificationIssue(
        Game game,
        Mod? mod,
        string code,
        string path,
        string description) =>
        new()
        {
            GameId = game.Id,
            GameName = game.Name,
            ModId = mod?.Id,
            ModName = mod?.Name,
            Code = code,
            Path = path,
            Description = description
        };

    private static string GetStableModBackupPath(string modDirectory, string destination)
    {
        var destinationIdentity = Path.GetFullPath(destination);
        if (OperatingSystem.IsWindows())
            destinationIdentity = destinationIdentity.ToUpperInvariant();
        var destinationKey = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(destinationIdentity)))
            .ToLowerInvariant();
        return Path.Combine(
            modDirectory,
            "backups",
            $"{destinationKey}-{Path.GetFileName(destination)}");
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return Path.GetFullPath(left).Equals(Path.GetFullPath(right), comparison);
    }

    private static bool PathsEqualSafely(string left, string right)
    {
        try
        {
            return PathsEqual(left, right);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TryGetRelativeGamePath(
        string gamePath,
        string destinationPath,
        out string relativePath)
    {
        relativePath = Path.GetRelativePath(Path.GetFullPath(gamePath), Path.GetFullPath(destinationPath));
        return !Path.IsPathRooted(relativePath)
            && !relativePath.Equals(".", OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal)
            && !relativePath.Equals("..", OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal)
            && !relativePath.StartsWith(".." + Path.DirectorySeparatorChar, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal)
            && !relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
    }

    private async Task<IReadOnlyList<ModDeploymentFile>> EnrichAndPersistDeploymentsAsync(
        Mod mod,
        IReadOnlyList<ModDeploymentFile> deployments,
        CancellationToken cancellationToken,
        IReadOnlyList<ModDeploymentFile>? retired = null)
    {
        var result = new List<ModDeploymentFile>();
        foreach (var deployment in deployments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = deployment.SourcePath;
            if (string.IsNullOrWhiteSpace(source))
                source = FindVerificationSource(mod, deployment.DestinationPath) ?? string.Empty;

            var destinationInfo = new FileInfo(deployment.DestinationPath);
            result.Add(deployment with
            {
                GameId = mod.GameId,
                ModId = mod.Id,
                FileName = Path.GetFileName(deployment.DestinationPath),
                SourcePath = source,
                Sha256 = await CalculateSha256Async(deployment.DestinationPath, cancellationToken),
                Size = destinationInfo.Exists ? destinationInfo.Length : 0,
                DeployedAt = DateTimeOffset.UtcNow
            });
        }

        await PersistRegistryAsync(result, retired ?? [], cancellationToken);
        return result;
    }

    private static async Task EnsureRegistryTableAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS DeploymentRegistry (
                GameId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                FileName TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                DestinationPath TEXT NOT NULL,
                Method TEXT NOT NULL,
                Sha256 TEXT NOT NULL,
                Size INTEGER NOT NULL,
                DeployedAt TEXT NOT NULL,
                PRIMARY KEY (ModId, DestinationPath)
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task PersistRegistryAsync(
        IReadOnlyList<ModDeploymentFile> deployments,
        IReadOnlyList<ModDeploymentFile> retired,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureRegistryTableAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction();

        foreach (var file in retired)
        {
            if (!file.Method.Equals("UNCHANGED", StringComparison.OrdinalIgnoreCase)
                && Path.Exists(file.DestinationPath))
            {
                throw new IOException("Wycofywany plik loadera pojawił się ponownie; aktualizacja została cofnięta.");
            }

            await using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = """
                DELETE FROM DeploymentRegistry
                WHERE GameId = $gameId AND ModId = $modId AND DestinationPath = $destination;
                """;
            delete.Parameters.AddWithValue("$gameId", file.GameId.ToString("D"));
            delete.Parameters.AddWithValue("$modId", file.ModId.ToString("D"));
            delete.Parameters.AddWithValue("$destination", file.DestinationPath);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var deployment in deployments)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO DeploymentRegistry
                    (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
                VALUES
                    ($gameId, $modId, $fileName, $sourcePath, $destinationPath, $method, $sha256, $size, $deployedAt)
                ON CONFLICT(ModId, DestinationPath) DO UPDATE SET
                    GameId = excluded.GameId,
                    FileName = excluded.FileName,
                    SourcePath = excluded.SourcePath,
                    Method = CASE
                        WHEN excluded.Method = 'UNCHANGED' AND DeploymentRegistry.Method <> 'UNCHANGED'
                            THEN DeploymentRegistry.Method
                        ELSE excluded.Method
                    END,
                    Sha256 = excluded.Sha256,
                    Size = excluded.Size,
                    DeployedAt = excluded.DeployedAt;
                """;
            command.Parameters.AddWithValue("$gameId", deployment.GameId.ToString("D"));
            command.Parameters.AddWithValue("$modId", deployment.ModId.ToString("D"));
            command.Parameters.AddWithValue("$fileName", deployment.FileName);
            command.Parameters.AddWithValue("$sourcePath", deployment.SourcePath);
            command.Parameters.AddWithValue("$destinationPath", deployment.DestinationPath);
            command.Parameters.AddWithValue("$method", deployment.Method);
            command.Parameters.AddWithValue("$sha256", deployment.Sha256);
            command.Parameters.AddWithValue("$size", deployment.Size);
            command.Parameters.AddWithValue("$deployedAt", deployment.DeployedAt.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var gameId = deployments.FirstOrDefault()?.GameId
            ?? retired.FirstOrDefault()?.GameId;
        if (gameId.HasValue)
        {
            await SqliteModConflictStore.RefreshGameAsync(
                connection,
                (SqliteTransaction)transaction,
                gameId.Value,
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task RemoveRegistryAsync(
        Mod mod,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureRegistryTableAsync(connection, cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM DeploymentRegistry WHERE ModId = $modId;";
        command.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await SqliteModConflictStore.RefreshGameAsync(
            connection,
            transaction,
            mod.GameId,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task RemoveRegistryEntryAsync(
        ModDeploymentFile deployment,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureRegistryTableAsync(connection, cancellationToken);
        await EnsureInstallTransactionTablesAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction();

        var storedPaths = new List<string>();
        await using (var pathsCommand = connection.CreateCommand())
        {
            pathsCommand.Transaction = transaction;
            pathsCommand.CommandText = """
                SELECT DestinationPath FROM DeploymentRegistry
                WHERE GameId = $gameId AND ModId = $modId;
                """;
            pathsCommand.Parameters.AddWithValue("$gameId", deployment.GameId.ToString("D"));
            pathsCommand.Parameters.AddWithValue("$modId", deployment.ModId.ToString("D"));
            await using var reader = await pathsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var storedPath = reader.GetString(0);
                if (PathsEqualSafely(storedPath, deployment.DestinationPath))
                    storedPaths.Add(storedPath);
            }
        }
        if (!storedPaths.Contains(deployment.DestinationPath, StringComparer.Ordinal))
            storedPaths.Add(deployment.DestinationPath);

        var pendingSnapshots = new List<(string TransactionId, string Json)>();
        await using (var snapshotsCommand = connection.CreateCommand())
        {
            snapshotsCommand.Transaction = transaction;
            snapshotsCommand.CommandText = """
                SELECT TransactionId, PreviousRegistryJson FROM InstallTransactions
                WHERE GameId = $gameId AND ModId = $modId
                    AND State NOT IN ('COMPLETED', 'ROLLED_BACK');
                """;
            snapshotsCommand.Parameters.AddWithValue("$gameId", deployment.GameId.ToString("D"));
            snapshotsCommand.Parameters.AddWithValue("$modId", deployment.ModId.ToString("D"));
            await using var reader = await snapshotsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var transactionId = reader.GetString(0);
                var json = reader.GetString(1);
                var snapshot = JsonSerializer.Deserialize<List<ModDeploymentFile>>(json) ?? [];
                var filteredSnapshot = snapshot
                    .Where(entry => entry.ModId != deployment.ModId
                        || !PathsEqualSafely(entry.DestinationPath, deployment.DestinationPath))
                    .ToList();
                if (filteredSnapshot.Count != snapshot.Count)
                    pendingSnapshots.Add((transactionId, JsonSerializer.Serialize(filteredSnapshot)));
            }
        }

        foreach (var snapshot in pendingSnapshots)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE InstallTransactions SET PreviousRegistryJson = $json
                WHERE TransactionId = $transactionId;
                """;
            update.Parameters.AddWithValue("$json", snapshot.Json);
            update.Parameters.AddWithValue("$transactionId", snapshot.TransactionId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var storedPath in storedPaths)
        {
            await using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = """
                DELETE FROM DeploymentRegistry
                WHERE GameId = $gameId AND ModId = $modId AND DestinationPath = $destinationPath;
                """;
            delete.Parameters.AddWithValue("$gameId", deployment.GameId.ToString("D"));
            delete.Parameters.AddWithValue("$modId", deployment.ModId.ToString("D"));
            delete.Parameters.AddWithValue("$destinationPath", storedPath);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await SqliteModConflictStore.RefreshGameAsync(
            connection,
            transaction,
            deployment.GameId,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<ModDeploymentFile>> LoadRegistryAsync(
        Mod mod,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureRegistryTableAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt
            FROM DeploymentRegistry
            WHERE ModId = $modId;
            """;
        command.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var records = new List<ModDeploymentFile>();
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(new ModDeploymentFile
            {
                GameId = Guid.Parse(reader.GetString(0)),
                ModId = Guid.Parse(reader.GetString(1)),
                FileName = reader.GetString(2),
                SourcePath = reader.GetString(3),
                DestinationPath = reader.GetString(4),
                Method = reader.GetString(5),
                Sha256 = reader.GetString(6),
                Size = reader.GetInt64(7),
                DeployedAt = DateTimeOffset.Parse(reader.GetString(8))
            });
        }
        return records;
    }

    private async Task<Guid> BeginInstallTransactionAsync(
        Mod mod,
        Game game,
        CancellationToken cancellationToken)
    {
        var transactionId = Guid.NewGuid();
        var previousRegistry = await LoadRegistryAsync(mod, cancellationToken);
        var now = DateTimeOffset.UtcNow.ToString("O");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureInstallTransactionTablesAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO InstallTransactions
                (TransactionId, GameId, GameName, ModId, ModName, InstallPath,
                 PreviousRegistryJson, State, StartedAt, UpdatedAt)
            VALUES
                ($transactionId, $gameId, $gameName, $modId, $modName, $installPath,
                 $previousRegistry, 'PREPARING', $now, $now);
            """;
        command.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
        command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
        command.Parameters.AddWithValue("$gameName", game.Name);
        command.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
        command.Parameters.AddWithValue("$modName", mod.Name);
        command.Parameters.AddWithValue("$installPath", Path.GetFullPath(game.InstallPath));
        command.Parameters.AddWithValue(
            "$previousRegistry",
            JsonSerializer.Serialize(previousRegistry));
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return transactionId;
    }

    private async Task RecordInstallFileIntentAsync(
        Guid transactionId,
        Guid fileId,
        string sourcePath,
        string destinationPath,
        string sourceSha256,
        bool originalExisted,
        string? originalBackupPath,
        string originalBackupSha256,
        long originalBackupSize,
        string stagingPath,
        IReadOnlyList<string> createdDirectories,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureInstallTransactionTablesAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction();

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO InstallTransactionFiles
                    (Id, TransactionId, Sequence, SourcePath, DestinationPath, SourceSha256,
                     OriginalExisted, OriginalBackupPath, OriginalBackupSha256,
                     OriginalBackupSize, StagingPath, CreatedDirectoriesJson, State, Method)
                SELECT
                    $id, $transactionId, COALESCE(MAX(Sequence), -1) + 1, $sourcePath,
                    $destinationPath, $sourceSha256, $originalExisted, $backupPath,
                    $backupSha256, $backupSize, $stagingPath, $directories, 'PREPARED', ''
                FROM InstallTransactionFiles
                WHERE TransactionId = $transactionId;
                """;
            command.Parameters.AddWithValue("$id", fileId.ToString("D"));
            command.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
            command.Parameters.AddWithValue("$sourcePath", Path.GetFullPath(sourcePath));
            command.Parameters.AddWithValue("$destinationPath", Path.GetFullPath(destinationPath));
            command.Parameters.AddWithValue("$sourceSha256", sourceSha256);
            command.Parameters.AddWithValue("$originalExisted", originalExisted ? 1 : 0);
            command.Parameters.AddWithValue("$backupPath", (object?)originalBackupPath ?? DBNull.Value);
            command.Parameters.AddWithValue("$backupSha256", originalBackupSha256);
            command.Parameters.AddWithValue("$backupSize", originalBackupSize);
            command.Parameters.AddWithValue("$stagingPath", Path.GetFullPath(stagingPath));
            command.Parameters.AddWithValue(
                "$directories",
                JsonSerializer.Serialize(createdDirectories));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE InstallTransactions
                SET State = 'INSTALLING', UpdatedAt = $now
                WHERE TransactionId = $transactionId;
                """;
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private string InstallPreimageRoot => Path.Combine(_paths.BackupsDirectory, ".relay-install-preimages");

    private string GetInstallPreimageDirectory(Guid transactionId) =>
        Path.Combine(InstallPreimageRoot, $"txn-{transactionId:N}");

    private async Task ReleaseInstallPreimagesAsync(Guid transactionId)
    {
        var directory = GetInstallPreimageDirectory(transactionId);
        if (!Directory.Exists(directory))
            return;

        try
        {
            using var lease = PinFileParent(directory);
            EnsureNoReparsePoints(InstallPreimageRoot, directory);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(file);
                if (!(name.Length == 64 && name.All(Uri.IsHexDigit))
                    && !(Path.GetExtension(name) == ".tmp"
                        && Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _)))
                    continue;

                using var fileLease = PinFileParent(file);
                EnsureNoReparsePoints(directory, file);
                File.Delete(file);
            }
            Directory.Delete(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await LogPreimageCleanupFailureAsync(
                $"Nie można usunąć kopii zakończonej transakcji instalacji {transactionId:D}: {exception.Message}");
        }
    }

    private async Task LogPreimageCleanupFailureAsync(string message)
    {
        try
        {
            await _logger.WriteAsync("WARN", message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError($"{message} Błąd zapisu dziennika: {exception.Message}");
        }
    }

    private async Task RetryCompletedPreimageCleanupAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(InstallPreimageRoot))
            return;

        var pendingCleanup = new List<Guid>();
        using (PinFileParent(Path.Combine(InstallPreimageRoot, ".relay-transactions")))
        {
            foreach (var directory in Directory.EnumerateDirectories(InstallPreimageRoot, "txn-*"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(directory);
                if (name.StartsWith("txn-", StringComparison.Ordinal)
                    && Guid.TryParseExact(name[4..], "N", out var transactionId))
                    pendingCleanup.Add(transactionId);
            }
        }

        if (pendingCleanup.Count == 0)
            return;

        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create($"Data Source={_paths.DatabasePath}");
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM InstallTransactions
            WHERE TransactionId = $id AND State IN ('COMPLETED', 'ROLLED_BACK');
            """;
        var id = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var transactionId in pendingCleanup)
        {
            cancellationToken.ThrowIfCancellationRequested();
            id.Value = transactionId.ToString("D");
            if (await command.ExecuteScalarAsync(cancellationToken) is not null)
                await ReleaseInstallPreimagesAsync(transactionId);
        }
    }

    private async Task MarkInstallFileDeployedAsync(
        Guid fileId,
        string method,
        CancellationToken cancellationToken)
    {
        await UpdateInstallFileStateAsync(
            fileId,
            "DEPLOYED",
            method,
            cancellationToken);
    }

    private async Task MarkInstallFileRolledBackAsync(
        Guid fileId,
        CancellationToken cancellationToken)
    {
        await UpdateInstallFileStateAsync(
            fileId,
            "ROLLED_BACK",
            null,
            cancellationToken);
    }

    private async Task UpdateInstallFileStateAsync(
        Guid fileId,
        string state,
        string? method,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureInstallTransactionTablesAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE InstallTransactionFiles
            SET State = $state, Method = COALESCE($method, Method)
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$method", (object?)method ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", fileId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task SetInstallTransactionStateAsync(
        Guid transactionId,
        string state,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureInstallTransactionTablesAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE InstallTransactions
            SET State = $state, ErrorMessage = $errorMessage, UpdatedAt = $now
            WHERE TransactionId = $transactionId;
            """;
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$errorMessage", (object?)errorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (state is "COMPLETED" or "ROLLED_BACK")
            await ReleaseInstallPreimagesAsync(transactionId);
    }

    private async Task<IReadOnlyList<string>> RollBackInstallTransactionAsync(
        Guid transactionId,
        CancellationToken cancellationToken)
    {
        var pending = await LoadInstallTransactionAsync(transactionId, cancellationToken)
            ?? throw new InvalidOperationException($"Nie znaleziono transakcji instalacji {transactionId}.");
        await SetInstallTransactionStateAsync(
            transactionId,
            "ROLLING_BACK",
            null,
            cancellationToken);
        var files = await LoadInstallFileJournalAsync(transactionId, cancellationToken);
        var failures = new List<string>();
        foreach (var file in files.OrderByDescending(file => file.Sequence))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await RollBackInstallFileAsync(
                    pending,
                    file,
                    cancellationToken);
                await MarkInstallFileRolledBackAsync(file.Id, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures.Add($"{file.DestinationPath}: {exception.Message}");
            }
        }

        if (failures.Count == 0)
        {
            try
            {
                await RestoreRegistrySnapshotAsync(pending, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures.Add($"Nie udało się odtworzyć rejestru wdrożeń: {exception.Message}");
            }
        }

        return failures;
    }

    private async Task RollBackInstallFileAsync(
        PendingInstallTransaction pending,
        InstallFileJournal file,
        CancellationToken cancellationToken)
    {
        var installRoot = Path.GetFullPath(pending.InstallPath);
        EnsureNoReparsePoints(installRoot, file.DestinationPath);
        EnsureNoReparsePoints(installRoot, file.StagingPath);

        if (File.Exists(file.StagingPath))
        {
            using var directoryLease = PinFileParent(file.StagingPath);
            EnsureNoReparsePoints(installRoot, file.StagingPath);
            await Task.Run(() => File.Delete(file.StagingPath), cancellationToken);
        }

        var destinationExists = File.Exists(file.DestinationPath);
        var currentHash = destinationExists
            ? await CalculateSha256Async(file.DestinationPath, cancellationToken)
            : string.Empty;
        if (destinationExists
            && !string.Equals(currentHash, file.SourceSha256, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(currentHash, file.OriginalBackupSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(
                "Plik docelowy ma nieznaną zawartość; Relay nie nadpisze go automatycznie.");
        }

        if (file.OriginalExisted)
        {
            if (destinationExists && string.Equals(
                    currentHash,
                    file.OriginalBackupSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                await RemoveCreatedDirectoriesAsync(file.CreatedDirectories, installRoot, cancellationToken);
                return;
            }

            if (string.IsNullOrWhiteSpace(file.OriginalBackupPath))
                throw new IOException("Brak ścieżki do backupu oryginalnego pliku.");
            EnsureNoReparsePoints(_paths.BackupsDirectory, file.OriginalBackupPath);
            if (!File.Exists(file.OriginalBackupPath))
                throw new FileNotFoundException("Nie znaleziono backupu oryginalnego pliku.", file.OriginalBackupPath);

            var backupInfo = new FileInfo(file.OriginalBackupPath);
            if (backupInfo.Length != file.OriginalBackupSize
                || string.IsNullOrWhiteSpace(file.OriginalBackupSha256))
            {
                throw new IOException("Backup oryginalnego pliku nie przeszedł weryfikacji SHA-256.");
            }

            await RestoreVerifiedBackupAsync(
                new GameBackupFile
                {
                    Path = file.OriginalBackupPath,
                    Size = file.OriginalBackupSize,
                    Sha256 = file.OriginalBackupSha256
                },
                file.DestinationPath, installRoot,
                destinationExists ? currentHash : null, cancellationToken,
                $"{file.StagingPath}.restore");
        }
        else if (destinationExists)
        {
            using var directoryLease = PinFileParent(file.DestinationPath);
            EnsureNoReparsePoints(installRoot, file.DestinationPath);
            var current = await CalculateSha256Async(file.DestinationPath, cancellationToken);
            if (string.IsNullOrEmpty(current)
                || !string.Equals(current, file.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Plik nie odpowiada wdrożeniu tej transakcji; usunięcie zostało zablokowane.");
            await Task.Run(() => File.Delete(file.DestinationPath), cancellationToken);
        }

        await RemoveCreatedDirectoriesAsync(file.CreatedDirectories, installRoot, cancellationToken);
    }

    private static async Task RemoveCreatedDirectoriesAsync(
        IReadOnlyList<string> directories,
        string installRoot,
        CancellationToken cancellationToken)
    {
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoReparsePoints(installRoot, directory);
            if (Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                await Task.Run(() => Directory.Delete(directory), cancellationToken);
            }
        }
    }

    private async Task RestoreRegistrySnapshotAsync(
        PendingInstallTransaction pending,
        CancellationToken cancellationToken)
    {
        var deployments = JsonSerializer.Deserialize<List<ModDeploymentFile>>(
            pending.PreviousRegistryJson) ?? [];
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureRegistryTableAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM DeploymentRegistry WHERE ModId = $modId;";
            delete.Parameters.AddWithValue("$modId", pending.ModId.ToString("D"));
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var deployment in deployments)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO DeploymentRegistry
                    (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
                VALUES
                    ($gameId, $modId, $fileName, $sourcePath, $destinationPath, $method, $sha256, $size, $deployedAt);
                """;
            insert.Parameters.AddWithValue("$gameId", deployment.GameId.ToString("D"));
            insert.Parameters.AddWithValue("$modId", deployment.ModId.ToString("D"));
            insert.Parameters.AddWithValue("$fileName", deployment.FileName);
            insert.Parameters.AddWithValue("$sourcePath", deployment.SourcePath);
            insert.Parameters.AddWithValue("$destinationPath", deployment.DestinationPath);
            insert.Parameters.AddWithValue("$method", deployment.Method);
            insert.Parameters.AddWithValue("$sha256", deployment.Sha256);
            insert.Parameters.AddWithValue("$size", deployment.Size);
            insert.Parameters.AddWithValue("$deployedAt", deployment.DeployedAt.ToString("O"));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverInterruptedInstallsAsync(
        CancellationToken cancellationToken = default)
    {
        var transactions = await LoadInterruptedInstallTransactionsAsync(cancellationToken);
        try
        {
            await RetryCompletedPreimageCleanupAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            await LogPreimageCleanupFailureAsync($"Nie można ponowić sprzątania kopii transakcyjnych: {exception.Message}");
        }
        var results = new List<ModInstallRecoveryResult>();
        foreach (var pending in transactions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var game = _gameRepository is null
                ? new Game { Id = pending.GameId, Name = pending.GameName, InstallPath = pending.InstallPath }
                : (await _gameRepository.GetAllAsync(cancellationToken))
                    .FirstOrDefault(candidate => candidate.Id == pending.GameId);
            if (game is null
                || !string.Equals(
                    Path.GetFullPath(game.InstallPath),
                    Path.GetFullPath(pending.InstallPath),
                    OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal))
            {
                const string reason = "Ścieżka instalacji gry zmieniła się lub gra nie jest już w bibliotece. "
                    + "Przywracanie zostało zablokowane.";
                await SetInstallTransactionStateAsync(
                    pending.TransactionId,
                    "RECOVERY_BLOCKED",
                    reason,
                    cancellationToken);
                results.Add(new ModInstallRecoveryResult
                {
                    TransactionId = pending.TransactionId,
                    GameId = pending.GameId,
                    ModName = pending.ModName,
                    RollbackCompleted = false,
                    Description = reason
                });
                continue;
            }

            using var operation = _gameOperations?.BeginOperation(game.Id);
            if (await _runningGameDetector.IsRunningAsync(game, cancellationToken))
            {
                const string reason = "Gra jest uruchomiona. Odzyskiwanie zostało odroczone.";
                await SetInstallTransactionStateAsync(
                    pending.TransactionId,
                    "RECOVERY_BLOCKED",
                    reason,
                    cancellationToken);
                results.Add(new ModInstallRecoveryResult
                {
                    TransactionId = pending.TransactionId,
                    GameId = pending.GameId,
                    ModName = pending.ModName,
                    RollbackCompleted = false,
                    Description = reason
                });
                continue;
            }

            try
            {
                var failures = await RollBackInstallTransactionAsync(
                    pending.TransactionId,
                    cancellationToken);
                var completed = failures.Count == 0;
                var description = completed
                    ? $"Odzyskano niedokończoną instalację moda „{pending.ModName}”; zmiany zostały cofnięte."
                    : $"Nie udało się bezpiecznie cofnąć instalacji moda „{pending.ModName}”: "
                        + string.Join(" ", failures);
                await SetInstallTransactionStateAsync(
                    pending.TransactionId,
                    completed ? "ROLLED_BACK" : "RECOVERY_BLOCKED",
                    completed ? null : description,
                    cancellationToken);
                if (!completed)
                    await MarkModInstallFailedAsync(pending, cancellationToken);
                results.Add(new ModInstallRecoveryResult
                {
                    TransactionId = pending.TransactionId,
                    GameId = pending.GameId,
                    ModName = pending.ModName,
                    RollbackCompleted = completed,
                    Description = description
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                var description = $"Nie udało się bezpiecznie cofnąć instalacji moda „{pending.ModName}”: "
                    + exception.Message;
                await SetInstallTransactionStateAsync(
                    pending.TransactionId,
                    "RECOVERY_BLOCKED",
                    description,
                    cancellationToken);
                await MarkModInstallFailedAsync(pending, cancellationToken);
                results.Add(new ModInstallRecoveryResult
                {
                    TransactionId = pending.TransactionId,
                    GameId = pending.GameId,
                    ModName = pending.ModName,
                    RollbackCompleted = false,
                    Description = description
                });
            }
        }

        return results;
    }

    private async Task MarkModInstallFailedAsync(
        PendingInstallTransaction pending,
        CancellationToken cancellationToken)
    {
        if (_modRepository is null)
            return;
        var mods = await _modRepository.GetByGameAsync(pending.GameId, cancellationToken);
        var mod = mods.FirstOrDefault(candidate => candidate.Id == pending.ModId);
        if (mod is not null)
        {
            await _modRepository.UpsertAsync(
                mod with { Status = "BŁĄD" },
                cancellationToken);
        }
    }

    private async Task<PendingInstallTransaction?> LoadInstallTransactionAsync(
        Guid transactionId,
        CancellationToken cancellationToken)
    {
        var transactions = await LoadInterruptedInstallTransactionsAsync(
            cancellationToken,
            transactionId);
        return transactions.FirstOrDefault();
    }

    private async Task<IReadOnlyList<PendingInstallTransaction>> LoadInterruptedInstallTransactionsAsync(
        CancellationToken cancellationToken,
        Guid? transactionId = null)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureInstallTransactionTablesAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TransactionId, GameId, GameName, ModId, ModName, InstallPath, PreviousRegistryJson
            FROM InstallTransactions
            WHERE State NOT IN ('COMPLETED', 'ROLLED_BACK')
                AND ($transactionId IS NULL OR TransactionId = $transactionId)
            ORDER BY StartedAt;
            """;
        command.Parameters.AddWithValue(
            "$transactionId",
            (object?)transactionId?.ToString("D") ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var transactions = new List<PendingInstallTransaction>();
        while (await reader.ReadAsync(cancellationToken))
        {
            transactions.Add(new PendingInstallTransaction(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.GetString(2),
                Guid.Parse(reader.GetString(3)),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6)));
        }
        return transactions;
    }

    private async Task<IReadOnlyList<InstallFileJournal>> LoadInstallFileJournalAsync(
        Guid transactionId,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureInstallTransactionTablesAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Sequence, SourcePath, DestinationPath, SourceSha256, OriginalExisted,
                   OriginalBackupPath, OriginalBackupSha256, OriginalBackupSize, StagingPath,
                   CreatedDirectoriesJson
            FROM InstallTransactionFiles
            WHERE TransactionId = $transactionId
            ORDER BY Sequence;
            """;
        command.Parameters.AddWithValue("$transactionId", transactionId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var files = new List<InstallFileJournal>();
        while (await reader.ReadAsync(cancellationToken))
        {
            files.Add(new InstallFileJournal(
                Guid.Parse(reader.GetString(0)),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5) != 0,
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetString(7),
                reader.GetInt64(8),
                reader.GetString(9),
                JsonSerializer.Deserialize<List<string>>(reader.GetString(10)) ?? []));
        }
        return files;
    }

    private static Task EnsureInstallTransactionTablesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        return EnsureInstallTransactionTablesCoreAsync(connection, cancellationToken);
    }

    private static async Task EnsureInstallTransactionTablesCoreAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS InstallTransactions (
                TransactionId TEXT NOT NULL PRIMARY KEY,
                GameId TEXT NOT NULL,
                GameName TEXT NOT NULL,
                ModId TEXT NOT NULL,
                ModName TEXT NOT NULL,
                InstallPath TEXT NOT NULL,
                PreviousRegistryJson TEXT NOT NULL,
                State TEXT NOT NULL,
                ErrorMessage TEXT NULL,
                StartedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS InstallTransactionFiles (
                Id TEXT NOT NULL PRIMARY KEY,
                TransactionId TEXT NOT NULL,
                Sequence INTEGER NOT NULL,
                SourcePath TEXT NOT NULL,
                DestinationPath TEXT NOT NULL,
                SourceSha256 TEXT NOT NULL,
                OriginalExisted INTEGER NOT NULL,
                OriginalBackupPath TEXT NULL,
                OriginalBackupSha256 TEXT NOT NULL,
                OriginalBackupSize INTEGER NOT NULL,
                StagingPath TEXT NOT NULL,
                CreatedDirectoriesJson TEXT NOT NULL,
                State TEXT NOT NULL,
                Method TEXT NOT NULL,
                UNIQUE (TransactionId, Sequence)
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IReadOnlyList<string> GetMissingDirectories(
        string installRoot,
        string destinationDirectory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("Katalog instalacji gry nie jest dostępny.");
        if (current.Equals(root, comparison))
            return [];

        EnsurePathWithinDirectory(root, current);
        var missing = new List<string>();
        while (!Directory.Exists(current)
            && !current.Equals(root, comparison))
        {
            missing.Add(current);
            current = Path.GetDirectoryName(current)
                ?? throw new IOException("Nie można ustalić katalogu nadrzędnego wdrożenia.");
        }
        return missing;
    }

    private static void EnsurePathWithinDirectory(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(path);
        var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (fullPath.Equals(fullRoot, comparison) || !fullPath.StartsWith(prefix, comparison))
            throw new IOException($"Ścieżka znajduje się poza dozwolonym katalogiem: {path}");
    }

    internal static void EnsureNoReparsePoints(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()
            && fullPath.AsSpan(Path.GetPathRoot(fullPath)!.Length).Contains(':'))
            throw new IOException($"Ścieżka zawiera niedozwolony strumień pliku: {path}");
        EnsurePathWithinDirectory(fullRoot, fullPath);
        var current = fullPath;
        while (current is not null)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Ścieżka zawiera punkt ponownej analizy: {current}");
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // New destinations need not exist, but all existing ancestors must be checked.
            }
            current = Path.GetDirectoryName(current);
        }
    }

    private sealed class FileHandleLease : IDisposable
    {
        private readonly List<IDisposable> _handles = [];

        public void Add(IDisposable handle) => _handles.Add(handle);

        public void Dispose()
        {
            for (var index = _handles.Count - 1; index >= 0; index--)
                _handles[index].Dispose();
            _handles.Clear();
        }
    }

    internal static IDisposable PinFileParent(string path, bool createDirectories = false)
    {
        const uint readAttributes = 0x80;
        const uint openExisting = 3;
        const uint openDirectoryWithoutFollowingLinks = 0x02200000;
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new IOException("Brak katalogu nadrzędnego dla operacji plikowej.");
        var lease = new FileHandleLease();
        try
        {
            var chain = new Stack<string>();
            for (var current = parent; current is not null; current = Path.GetDirectoryName(current))
                chain.Push(current);

            while (chain.TryPop(out var directory))
            {
                if (createDirectories && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);
                if (!OperatingSystem.IsWindows())
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException($"Ścieżka zawiera dowiązanie: {directory}");
                    continue;
                }

                // Open the directory itself without sharing delete or write access.
                var handle = CreateFileW(directory, readAttributes, (uint)FileShare.Read, IntPtr.Zero,
                    openExisting, openDirectoryWithoutFollowingLinks, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new IOException($"Nie można zabezpieczyć katalogu: {directory}", new Win32Exception(error));
                }
                lease.Add(handle);
                if (!GetFileInformationByHandle(handle, out var info))
                    throw new IOException($"Nie można sprawdzić katalogu: {directory}", new Win32Exception(Marshal.GetLastWin32Error()));
                if ((info.FileAttributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory))
                    != (uint)FileAttributes.Directory)
                    throw new IOException($"Katalog jest dowiązaniem lub nie jest katalogiem: {directory}");
            }

            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static ModDeploymentRecoveryResult BlockedRecovery(string description) =>
        new() { Completed = false, Description = description };

    private static ModDeploymentRecoveryResult CompletedRecovery(string description) =>
        new() { Completed = true, Description = description };

    private static async Task<string> CalculateSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return string.Empty;
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public Task<ModImportResult> DisableAsync(
        Mod mod,
        CancellationToken cancellationToken = default) =>
        DisableCoreAsync(mod, requireCompleteWithdrawal: false, cancellationToken);

    public Task<ModImportResult> WithdrawForSafeScanAsync(
        Mod mod,
        CancellationToken cancellationToken = default) =>
        DisableCoreAsync(mod, requireCompleteWithdrawal: true, cancellationToken);

    private async Task<ModImportResult> DisableCoreAsync(
        Mod mod,
        bool requireCompleteWithdrawal,
        CancellationToken cancellationToken)
    {
        using var operation = _gameOperations?.BeginOperation(mod.GameId);
        if (IsManagedLoaderMod(mod) && _modRepository is not null)
        {
            var managedLoaderName = mod.ModType.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
                ? "BepInEx"
                : mod.ModType.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase)
                    ? "MelonLoader"
                    : null;
            if (managedLoaderName is not null)
            {
                var gameMods = await _modRepository.GetByGameAsync(mod.GameId, cancellationToken);
                var dependentMod = gameMods.FirstOrDefault(candidate =>
                    candidate.Id != mod.Id
                    && candidate.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                    && (managedLoaderName.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
                        ? candidate.ModType.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase)
                        : candidate.ModType.StartsWith("MelonLoader", StringComparison.OrdinalIgnoreCase)));
                if (dependentMod is not null)
                {
                    return new ModImportResult
                    {
                        Name = mod.Name,
                        ArchivePath = mod.ArchivePath ?? string.Empty,
                        ArchiveSize = mod.ArchiveSize,
                        Format = mod.Format,
                        ModType = mod.ModType,
                        Status = "OSTRZEŻENIE",
                        CopiedFiles = [],
                        BackupFiles = ParseList(mod.BackupFilesJson),
                        DeploymentFiles = ParseDeploymentFiles(mod.DeploymentFilesJson),
                        DeploymentMethod = mod.DeploymentMethod,
                        ErrorMessage =
                            $"{managedLoaderName} jest wymagany przez aktywny mod „{dependentMod.Name}”; wyłączenie lub usunięcie loadera zostało zablokowane."
                    };
                }
            }
        }
        var backupFiles = ParseList(mod.BackupFilesJson);
        var copiedFiles = ParseList(mod.CopiedFilesJson);
        var registry = await LoadRegistryAsync(mod, cancellationToken);
        var deployments = registry.Count > 0
            ? registry
            : ParseDeploymentFiles(mod.DeploymentFilesJson);
        var activeModIds = _modRepository is null
            ? new HashSet<Guid>()
            : (await _modRepository.GetByGameAsync(mod.GameId, cancellationToken))
                .Where(candidate => candidate.Id != mod.Id
                    && candidate.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                .Select(candidate => candidate.Id)
                .ToHashSet();
        IReadOnlyList<ModDeploymentFile> gameRegistry = activeModIds.Count == 0
            ? []
            : await LoadRegistryByGameAsync(mod.GameId, cancellationToken);

        if (deployments.Count == 0)
        {
            deployments = copiedFiles.Select(path => new ModDeploymentFile
            {
                GameId = mod.GameId,
                ModId = mod.Id,
                FileName = Path.GetFileName(path),
                SourcePath = FindVerificationSource(mod, path) ?? string.Empty,
                DestinationPath = path,
                Method = "UNKNOWN"
            }).ToList();
        }

        if (requireCompleteWithdrawal
            && deployments.Any(deployment =>
                deployment.Method.Equals("UNCHANGED", StringComparison.OrdinalIgnoreCase)))
        {
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = mod.ArchivePath ?? string.Empty,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "OSTRZEŻENIE",
                CopiedFiles = copiedFiles,
                BackupFiles = backupFiles,
                DeploymentFiles = deployments,
                DeploymentMethod = mod.DeploymentMethod,
                ErrorMessage = "Safe Scan nie może wycofać istniejącego wcześniej pliku gry; "
                    + "plik został zachowany, a jego pochodzenie wymaga sprawdzenia."
            };
        }

        var removed = new List<string>();
        var warnings = new List<string>();
        var game = _gameRepository is null
            ? null
            : (await _gameRepository.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == mod.GameId);

        foreach (var deployment in deployments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = deployment.DestinationPath;
            if (string.Equals(deployment.Method, "UNCHANGED", StringComparison.OrdinalIgnoreCase))
                continue;

            var installRoot = game?.InstallPath ?? Path.GetDirectoryName(Path.GetFullPath(destination));
            try
            {
                if (string.IsNullOrWhiteSpace(installRoot))
                    throw new IOException("Brak katalogu instalacji dla wdrożenia.");
                EnsureNoReparsePoints(installRoot, destination);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{deployment.FileName}: {exception.Message}");
                continue;
            }

            var destinationExists = File.Exists(destination);
            if (!destinationExists)
                continue;

            var safeToRemove = false;
            var observedDestinationHash = destinationExists
                ? await CalculateSha256Async(destination, cancellationToken)
                : string.Empty;
            if (!string.IsNullOrWhiteSpace(deployment.SourcePath) &&
                !string.IsNullOrWhiteSpace(deployment.Sha256) && destinationExists)
            {
                if (observedDestinationHash.Equals(deployment.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(deployment.Method, "COPY", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(deployment.Method, "SHARED", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(deployment.Method, "HARDLINK", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(deployment.Method, "UNCHANGED", StringComparison.OrdinalIgnoreCase)))
                {
                    safeToRemove = string.Equals(deployment.Method, "COPY", StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(deployment.Method, "SHARED", StringComparison.OrdinalIgnoreCase)
                                   ? await FilesAreSameAsync(deployment.SourcePath, destination, cancellationToken)
                                   : OperatingSystem.IsWindows()
                                     && !string.IsNullOrWhiteSpace(deployment.SourcePath)
                                     && AreHardlinks(deployment.SourcePath, destination);
                }
            }
            else
            {
                var source = string.IsNullOrWhiteSpace(deployment.SourcePath)
                    ? FindVerificationSource(mod, destination)
                    : deployment.SourcePath;
                if (destinationExists && source is not null)
                {
                    safeToRemove = await FilesAreSameAsync(source, destination, cancellationToken);
                    if (safeToRemove &&
                        string.Equals(deployment.Method, "HARDLINK", StringComparison.OrdinalIgnoreCase))
                        safeToRemove = OperatingSystem.IsWindows() && AreHardlinks(source, destination);
                }
            }

            if (!safeToRemove)
            {
                GameBackupFile? restoredOriginal;
                try
                {
                    restoredOriginal = await _gameBackups.GetVerifiedOriginalBackupAsync(
                        mod.GameId,
                        destination,
                        cancellationToken);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    warnings.Add($"{deployment.FileName}: nie można zweryfikować kopii oryginału: {exception.Message}");
                    continue;
                }

                if (restoredOriginal is not null && File.Exists(destination))
                {
                    var currentHash = await CalculateSha256Async(destination, cancellationToken);
                    var currentSize = new FileInfo(destination).Length;
                    if (currentSize == restoredOriginal.Size
                        && currentHash.Equals(restoredOriginal.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        var restoredSharedOwners = gameRegistry
                            .Where(entry => activeModIds.Contains(entry.ModId)
                                && PathsEqual(entry.DestinationPath, destination)
                                && entry.Sha256.Equals(currentHash, StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                        if (restoredSharedOwners.Length > 0)
                        {
                            await MarkSharedDeploymentOwnersAsync(restoredSharedOwners, cancellationToken);
                            continue;
                        }

                        removed.Add(destination);
                        continue;
                    }
                }

                warnings.Add($"{deployment.FileName}: plik został zmieniony, zastąpiony lub nie można potwierdzić jego pochodzenia.");
                continue;
            }

            var sharedOwners = gameRegistry
                .Where(entry => activeModIds.Contains(entry.ModId)
                    && PathsEqual(entry.DestinationPath, destination)
                    && entry.Sha256.Equals(observedDestinationHash, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (sharedOwners.Length > 0)
            {
                await MarkSharedDeploymentOwnersAsync(sharedOwners, cancellationToken);
                continue;
            }

            var hasRollbackBackup = backupFiles.Any(path =>
                Path.GetFileName(path).EndsWith(
                    "-" + Path.GetFileName(destination),
                    StringComparison.OrdinalIgnoreCase));
            GameBackupFile? originalBackup;
            try
            {
                originalBackup = await _gameBackups.GetVerifiedOriginalBackupAsync(
                    mod.GameId,
                    destination,
                    cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
                warnings.Add($"{deployment.FileName}: nie można zweryfikować kopii oryginału: {exception.Message}");
                continue;
            }

            if (hasRollbackBackup && originalBackup is null)
            {
                warnings.Add($"{deployment.FileName}: brakuje zweryfikowanej kopii oryginalnego pliku gry.");
                continue;
            }

            if (originalBackup is not null)
            {
                await RestoreVerifiedBackupAsync(
                    originalBackup,
                    destination,
                    installRoot,
                    destinationExists ? observedDestinationHash : null,
                    cancellationToken);
            }
            else if (destinationExists)
            {
                var currentHash = await CalculateSha256Async(destination, cancellationToken);
                if (!currentHash.Equals(observedDestinationHash, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"{deployment.FileName}: plik zmienił się podczas wyłączania moda.");
                    continue;
                }
                using var directoryLease = PinFileParent(destination);
                EnsureNoReparsePoints(installRoot, destination);
                await Task.Run(() => File.Delete(destination), cancellationToken);
            }
            else
                continue;

            removed.Add(destination);
        }

        if (warnings.Count == 0)
        {
            await RemoveRegistryAsync(mod, cancellationToken);
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = mod.ArchivePath ?? string.Empty,
                ArchiveSize = mod.ArchiveSize,
                Format = mod.Format,
                ModType = mod.ModType,
                Status = "WYŁĄCZONY",
                CopiedFiles = removed,
                BackupFiles = backupFiles,
                DeploymentFiles = deployments,
                DeploymentMethod = mod.DeploymentMethod,
                ErrorMessage = null
            };
        }

        return new ModImportResult
        {
            Name = mod.Name,
            ArchivePath = mod.ArchivePath ?? string.Empty,
            ArchiveSize = mod.ArchiveSize,
            Format = mod.Format,
            ModType = mod.ModType,
            Status = "OSTRZEŻENIE",
            CopiedFiles = removed,
            BackupFiles = backupFiles,
            DeploymentFiles = deployments,
            DeploymentMethod = mod.DeploymentMethod,
            ErrorMessage = "Nie usunięto niepotwierdzonych plików: " +
                           string.Join(" ", warnings)
        };
    }

    private static async Task RestoreVerifiedBackupAsync(
        GameBackupFile backup,
        string destination,
        string installRoot,
        string? expectedDestinationHash,
        CancellationToken cancellationToken,
        string? recoveryStage = null)
    {
        var directory = Path.GetDirectoryName(destination)
            ?? throw new IOException("Nie można ustalić katalogu pliku do przywrócenia.");
        using var backupLease = PinFileParent(backup.Path);
        EnsureNoReparsePoints(Path.GetDirectoryName(Path.GetFullPath(backup.Path))!, backup.Path);
        EnsureNoReparsePoints(installRoot, destination);
        using var directoryLease = PinFileParent(destination, createDirectories: true);
        var stagingPath = recoveryStage ?? Path.Combine(directory, $".relay-disable-{Guid.NewGuid():N}.tmp");
        if (!string.Equals(Path.GetDirectoryName(stagingPath), directory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("Plik tymczasowy odtworzenia musi być w katalogu docelowym.");
        EnsureNoReparsePoints(installRoot, stagingPath);
        if (recoveryStage is not null)
            File.Delete(stagingPath);
        try
        {
            await Task.Run(() => File.Copy(backup.Path, stagingPath, overwrite: false), cancellationToken);
            var stagingInfo = new FileInfo(stagingPath);
            var stagingHash = await CalculateSha256Async(stagingPath, cancellationToken);
            if (stagingInfo.Length != backup.Size
                || !stagingHash.Equals(backup.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"Kopia nie przeszła weryfikacji SHA-256: {backup.Path}");
            }

            if (expectedDestinationHash is null)
            {
                if (File.Exists(destination))
                    throw new IOException("Plik docelowy pojawił się podczas wyłączania moda.");
            }
            else
            {
                var currentHash = await CalculateSha256Async(destination, cancellationToken);
                if (!currentHash.Equals(expectedDestinationHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Plik docelowy zmienił się podczas wyłączania moda.");
            }

            EnsureNoReparsePoints(installRoot, destination);
            EnsureNoReparsePoints(installRoot, stagingPath);
            await Task.Run(
                () => File.Move(stagingPath, destination, overwrite: expectedDestinationHash is not null),
                cancellationToken);
        }
        finally
        {
            if (File.Exists(stagingPath))
                await Task.Run(() => File.Delete(stagingPath), CancellationToken.None);
        }
    }

    private static IReadOnlyList<string> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<ModDeploymentFile> ParseDeploymentFiles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<ModDeploymentFile>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? FindVerificationSource(Mod mod, string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(mod.ArchivePath))
            return null;
        if (mod.Format.Equals("PCK", StringComparison.OrdinalIgnoreCase))
            return mod.ArchivePath;

        var workDirectory = GetWorkDirectory(mod.ArchivePath, IsManagedLoaderMod(mod));
        if (!Directory.Exists(workDirectory))
            return null;
        var fileName = Path.GetFileName(destinationPath);
        return Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories)
            .FirstOrDefault(path => Path.GetFileName(path).Equals(fileName, StringComparison.OrdinalIgnoreCase));
    }

    internal static string GetWorkDirectory(string archivePath, bool loaderPackage)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(archivePath))
            ?? throw new InvalidDataException("Nie można ustalić katalogu archiwum moda.");
        var workRoot = Path.Combine(parent, "_work");
        if (!loaderPackage)
            return workRoot;

        var packageName = Path.GetFileNameWithoutExtension(archivePath);
        if (string.IsNullOrWhiteSpace(packageName)
            || packageName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException("Nazwa pakietu loadera jest nieprawidłowa.");
        }
        return Path.Combine(workRoot, packageName);
    }

    internal static bool IsManagedLoaderMod(Mod mod) =>
        mod.ModType.StartsWith("Relay Managed Loader:", StringComparison.OrdinalIgnoreCase);

    private static bool AreHardlinks(string source, string destination)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        using var sourceHandle = CreateFileW(source, 0x80000000, 1, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        using var destinationHandle = CreateFileW(destination, 0x80000000, 1, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        if (sourceHandle.IsInvalid || destinationHandle.IsInvalid)
            return false;
        if (!GetFileInformationByHandle(sourceHandle, out var sourceInfo)
            || !GetFileInformationByHandle(destinationHandle, out var destinationInfo))
            return false;
        return sourceInfo.VolumeSerialNumber == destinationInfo.VolumeSerialNumber
            && sourceInfo.FileIndexHigh == destinationInfo.FileIndexHigh
            && sourceInfo.FileIndexLow == destinationInfo.FileIndexLow;
    }

    public string FindGodotModDirectory(string installPath)
    {
        if (Directory.Exists(installPath))
        {
            foreach (var directory in EnumerateDirectoriesSafe(installPath))
            {
                var name = Path.GetFileName(directory);
                if (name.Equals("mods-unpacked", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("GodotModLoader", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("modloader", StringComparison.OrdinalIgnoreCase))
                {
                    return NormalizeGodotTargetDirectory(directory, installPath);
                }
            }

            var mods = Path.Combine(installPath, "mods");
            if (Directory.Exists(mods))
                return NormalizeGodotTargetDirectory(mods, installPath);
        }

        return NormalizeGodotTargetDirectory(
            Path.Combine(installPath, "mods-unpacked"),
            installPath);
    }

    private static string FindGodotManifest(string directory)
    {
        if (!Directory.Exists(directory))
            return string.Empty;
        return Directory.EnumerateFiles(directory, "manifest.json", SearchOption.AllDirectories).FirstOrDefault() ?? string.Empty;
    }

    private static bool IsGodotModLoaderManifest(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
            return false;
        try
        {
            var text = File.ReadAllText(manifestPath);
            return text.Contains("godot", StringComparison.OrdinalIgnoreCase)
                && (text.Contains("mod loader", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("mod_loader", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("modloader", StringComparison.OrdinalIgnoreCase));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool HasGodotModLoader(string installPath)
    {
        return DetectGodotModLoaderStatus(installPath) != GodotModLoaderStatus.BrakPotwierdzenia;
    }

    public GodotModLoaderStatus DetectGodotModLoader(string installPath)
    {
        return DetectGodotModLoaderStatus(installPath);
    }

    public BepInExInstallation DetectBepInEx(string installPath, string? executablePath = null) =>
        BepInExInspector.DetectInstallation(installPath, executablePath);

    private static GodotModLoaderStatus DetectGodotModLoaderStatus(string installPath)
    {
        if (!Directory.Exists(installPath))
            return GodotModLoaderStatus.BrakPotwierdzenia;
        foreach (var directory in EnumerateDirectoriesSafe(installPath))
        {
            var name = Path.GetFileName(directory);
            if (name.Equals("mods-unpacked", StringComparison.OrdinalIgnoreCase)
                || name.Equals("GodotModLoader", StringComparison.OrdinalIgnoreCase)
                || name.Equals("mod_loader", StringComparison.OrdinalIgnoreCase)
                || name.Equals("modloader", StringComparison.OrdinalIgnoreCase))
                return GodotModLoaderStatus.Zewnetrzny;
        }
        foreach (var file in Directory.EnumerateFiles(installPath, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (name.Contains("modloader", StringComparison.OrdinalIgnoreCase)
                || name.Contains("mod_loader", StringComparison.OrdinalIgnoreCase)
                || name.Contains("mod-loader", StringComparison.OrdinalIgnoreCase))
                return GodotModLoaderStatus.Zewnetrzny;
            if (file.EndsWith(".pck", StringComparison.OrdinalIgnoreCase)
                && PckContainsModLoader(file))
                return GodotModLoaderStatus.Wbudowany;
        }
        return GodotModLoaderStatus.BrakPotwierdzenia;
    }

    private static bool PckContainsModLoader(string pckPath)
    {
        try
        {
            using var stream = File.OpenRead(pckPath);
            var chunk = new byte[64 * 1024];
            var overlap = new byte[31];
            var overlapCount = 0;
            var scanned = 0L;
            const long scanLimit = 128 * 1024 * 1024;
            int read;
            while (scanned < scanLimit
                && (read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                var combined = new byte[overlapCount + read];
                Array.Copy(overlap, 0, combined, 0, overlapCount);
                Array.Copy(chunk, 0, combined, overlapCount, read);
                var text = System.Text.Encoding.ASCII.GetString(combined);
                if (text.Contains("mod_loader", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("modloader", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("mod loader", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("mods-unpacked", StringComparison.OrdinalIgnoreCase))
                    return true;
                overlapCount = Math.Min(overlap.Length, combined.Length);
                Array.Copy(combined, combined.Length - overlapCount, overlap, 0, overlapCount);
                scanned += read;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    private static string NormalizeGodotTargetDirectory(string targetDirectory, string installPath)
    {
        var root = Path.GetFullPath(installPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(targetDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!target.Equals(root, StringComparison.OrdinalIgnoreCase)
            && !target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Lokalizacja instalacji moda Godot znajduje się poza katalogiem gry.");
        return target;
    }

    private static string ResolveGodotPckDestination(string targetDirectory, string sourcePath)
    {
        var destination = Path.Combine(targetDirectory, Path.GetFileName(sourcePath));
        if (!File.Exists(destination))
            return destination;

        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var extension = Path.GetExtension(sourcePath);
        return Path.Combine(targetDirectory,
            $"{stem}-{Guid.NewGuid().ToString("N")[..8]}{extension}");
    }

    private async Task BackupAndCopyTransactionAsync(
        Guid transactionId,
        Mod mod,
        string source,
        string destination,
        Game game,
        string modDirectory,
        List<string> copiedFiles,
        List<string> backupFiles,
        List<ModDeploymentFile> deploymentFiles,
        CancellationToken cancellationToken,
        string? approvedSourceHash = null) =>
        await BackupAndCopyAsync(
            transactionId,
            source,
            destination,
            game,
            modDirectory,
            copiedFiles,
            backupFiles,
            deploymentFiles,
            cancellationToken,
            approvedSourceHash);

    private async Task BackupAndCopyAsync(
        Guid transactionId,
        string source,
        string destination,
        Game game,
        string modDirectory,
        List<string> copiedFiles,
        List<string> backupFiles,
        List<ModDeploymentFile> deploymentFiles,
        CancellationToken cancellationToken,
        string? approvedSourceHash)
    {
        EnsureNoReparsePoints(game.InstallPath, destination);
        EnsureNoReparsePoints(modDirectory, source);
        var sourceHash = await CalculateSha256Async(source, cancellationToken);
        if (string.IsNullOrWhiteSpace(sourceHash))
            throw new FileNotFoundException("Nie można odczytać pliku źródłowego moda.", source);
        if (approvedSourceHash is not null && !sourceHash.Equals(approvedSourceHash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Plik źródłowy loadera nie odpowiada SHA-256 sprawdzonemu przez SHIELD.");

        if (await FilesAreSameAsync(source, destination, cancellationToken))
        {
            copiedFiles.Add(destination);
            deploymentFiles.Add(new ModDeploymentFile
            {
                FileName = Path.GetFileName(destination),
                SourcePath = source,
                DestinationPath = destination,
                Method = "UNCHANGED"
            });
            return;
        }

        var destinationExisted = File.Exists(destination);
        var fileJournalId = Guid.NewGuid();
        string? backupPath = null;
        string? originalBackupPath = null;
        var originalBackupHash = string.Empty;
        long originalBackupSize = 0;
        if (destinationExisted)
        {
            originalBackupPath = await _gameBackups.BackupOriginalFileAsync(
                game,
                destination,
                cancellationToken);
            originalBackupHash = await CalculateSha256Async(originalBackupPath, cancellationToken);
            originalBackupSize = new FileInfo(originalBackupPath).Length;
            if (string.IsNullOrWhiteSpace(originalBackupHash))
                throw new IOException($"Nie można zweryfikować backupu oryginalnego pliku: {originalBackupPath}");

            var previousHash = await CalculateSha256Async(destination, cancellationToken);
            if (string.IsNullOrEmpty(previousHash))
                throw new IOException("Nie można odczytać poprzedniej zawartości pliku docelowego.");
            if (!originalBackupHash.Equals(previousHash, StringComparison.OrdinalIgnoreCase))
            {
                var preimageDirectory = GetInstallPreimageDirectory(transactionId);
                originalBackupPath = Path.Combine(preimageDirectory, previousHash);
                using var preimageLease = PinFileParent(originalBackupPath, createDirectories: true);
                EnsureNoReparsePoints(_paths.BackupsDirectory, originalBackupPath);
                if (!File.Exists(originalBackupPath))
                {
                    var temporaryBackup = Path.Combine(preimageDirectory, $"{fileJournalId:N}.tmp");
                    try
                    {
                        await Task.Run(() => File.Copy(destination, temporaryBackup, overwrite: false), cancellationToken);
                        if (!previousHash.Equals(await CalculateSha256Async(temporaryBackup, cancellationToken), StringComparison.OrdinalIgnoreCase))
                            throw new IOException("Plik docelowy zmienił się podczas zapisywania stanu do rollbacku.");
                        File.Move(temporaryBackup, originalBackupPath, overwrite: false);
                    }
                    finally
                    {
                        File.Delete(temporaryBackup);
                    }
                }
                originalBackupHash = await CalculateSha256Async(originalBackupPath, cancellationToken);
                if (!previousHash.Equals(originalBackupHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Kopia poprzedniego stanu pliku nie przeszła weryfikacji SHA-256.");
                originalBackupSize = new FileInfo(originalBackupPath).Length;
            }

            var stableBackupPath = GetStableModBackupPath(modDirectory, destination);
            EnsureNoReparsePoints(modDirectory, stableBackupPath);
            var backupDirectory = Path.GetDirectoryName(stableBackupPath)!;
            Directory.CreateDirectory(backupDirectory);
            backupPath = stableBackupPath;
            if (!File.Exists(stableBackupPath))
            {
                try
                {
                    await Task.Run(() => File.Copy(destination, stableBackupPath, overwrite: false), cancellationToken);
                    var destinationHash = await CalculateSha256Async(destination, cancellationToken);
                    var backupHash = await CalculateSha256Async(stableBackupPath, cancellationToken);
                    if (!destinationHash.Equals(backupHash, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"Weryfikacja SHA-256 kopii moda nie powiodła się: {stableBackupPath}");
                }
                catch
                {
                    if (File.Exists(stableBackupPath))
                        File.Delete(stableBackupPath);
                    throw;
                }
            }
            backupFiles.Add(backupPath);
        }

        var destinationDirectory = Path.GetDirectoryName(destination)!;
        var stagingPath = Path.Combine(
            destinationDirectory,
            $".relay-install-{transactionId:N}-{fileJournalId:N}.tmp");
        EnsureNoReparsePoints(game.InstallPath, stagingPath);
        var createdDirectories = GetMissingDirectories(game.InstallPath, destinationDirectory);
        await RecordInstallFileIntentAsync(
            transactionId,
            fileJournalId,
            source,
            destination,
            sourceHash,
            destinationExisted,
            originalBackupPath,
            originalBackupHash,
            originalBackupSize,
            stagingPath,
            createdDirectories,
            cancellationToken);

        using var directoryLease = PinFileParent(destination, createDirectories: true);
        var deployed = await TryDeployFileAsync(
            source,
            destination,
            stagingPath,
            game.InstallPath,
            sourceHash,
            destinationExisted,
            originalBackupHash,
            copyOnly: approvedSourceHash is not null,
            cancellationToken);
        await MarkInstallFileDeployedAsync(fileJournalId, deployed, cancellationToken);
        copiedFiles.Add(destination);
        deploymentFiles.Add(new ModDeploymentFile
        {
            FileName = Path.GetFileName(destination),
            SourcePath = source,
            DestinationPath = destination,
            Method = deployed
        });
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
        await using var sourceStream = File.OpenRead(source);
        await using var destinationStream = File.OpenRead(destination);
        var sourceBuffer = new byte[64 * 1024];
        var destinationBuffer = new byte[64 * 1024];
        int sourceRead;
        while ((sourceRead = await sourceStream.ReadAsync(sourceBuffer, cancellationToken)) > 0)
        {
            var destinationRead = await destinationStream.ReadAsync(destinationBuffer, cancellationToken);
            if (destinationRead != sourceRead ||
                !sourceBuffer.AsSpan(0, sourceRead).SequenceEqual(destinationBuffer.AsSpan(0, destinationRead)))
                return false;
        }
        return true;
    }

    private static async Task<string> TryDeployFileAsync(
        string source,
        string destination,
        string stagingPath,
        string installRoot,
        string sourceHash,
        bool destinationExisted,
        string previousHash,
        bool copyOnly,
        CancellationToken cancellationToken)
    {
        var sameVolume = string.Equals(
            Path.GetPathRoot(source),
            Path.GetPathRoot(destination),
            StringComparison.OrdinalIgnoreCase);
        var method = "COPY";
        if (!copyOnly && !ShouldUseCopy(source, destination) && sameVolume && OperatingSystem.IsWindows())
        {
            if (await Task.Run(() => CreateHardLinkW(stagingPath, source, IntPtr.Zero), cancellationToken))
                method = "HARDLINK";
            else if (File.Exists(stagingPath))
                throw new IOException("Nie można bezpiecznie utworzyć pliku tymczasowego wdrożenia.");
        }
        if (method == "COPY")
            await Task.Run(() => File.Copy(source, stagingPath, overwrite: false), cancellationToken);

        if (!sourceHash.Equals(await CalculateSha256Async(stagingPath, cancellationToken), StringComparison.OrdinalIgnoreCase))
            throw new IOException("SHA-256 przygotowanego wdrożenia różni się od źródła.");
        EnsureNoReparsePoints(installRoot, stagingPath);
        EnsureNoReparsePoints(installRoot, destination);
        if (destinationExisted)
        {
            var destinationHash = await CalculateSha256Async(destination, cancellationToken);
            if (!destinationHash.Equals(previousHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Plik docelowy zmienił się po przygotowaniu kopii do przywrócenia.");
            }
        }
        await Task.Run(
            () => File.Move(stagingPath, destination, overwrite: destinationExisted),
            cancellationToken);
        return method;
    }

    private static bool ShouldUseCopy(string source, string destination)
    {
        var extension = Path.GetExtension(source);
        if (extension.Equals(".pak", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ucas", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".utoc", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".sig", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pck", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".rar", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".7z", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".sav", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".save", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ini", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".dat", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".db", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".log", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static string GetDeploymentMethod(IReadOnlyCollection<ModDeploymentFile> files)
    {
        var methods = files.Select(file => file.Method)
            .Where(method => method is "HARDLINK" or "COPY")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return methods.Length switch
        {
            0 => "Nieznana",
            1 => methods[0],
            _ => "MIXED"
        };
    }

    private async Task CopyGodotModFolderAsync(
        Guid transactionId,
        string sourceFolder,
        string targetDirectory,
        string modName,
        Mod mod,
        Game game,
        string modDirectory,
        List<string> copiedFiles,
        List<string> backupFiles,
        List<ModDeploymentFile> deploymentFiles,
        CancellationToken cancellationToken)
    {
        var destinationRoot = Path.Combine(targetDirectory, SanitizeFolderName(modName));
        foreach (var source in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories)
                     .Where(path => !Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                         && !Path.GetExtension(path).Equals(".rar", StringComparison.OrdinalIgnoreCase)
                         && !Path.GetExtension(path).Equals(".7z", StringComparison.OrdinalIgnoreCase)
                         && !Path.GetExtension(path).Equals(".pck", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceFolder, source);
            var destination = Path.Combine(destinationRoot, relative);
            await BackupAndCopyTransactionAsync(transactionId, mod, source, destination, game, modDirectory,
                copiedFiles, backupFiles, deploymentFiles, cancellationToken);
        }
    }

    public string FindUnityModDirectory(string installPath)
    {
        if (Directory.Exists(installPath))
        {
            foreach (var directory in EnumerateDirectoriesSafe(installPath))
            {
                var name = Path.GetFileName(directory);
                if (name.Equals("Managed", StringComparison.OrdinalIgnoreCase))
                    return NormalizeTargetDirectory(directory);
            }

            foreach (var directory in EnumerateDirectoriesSafe(installPath))
            {
                var name = Path.GetFileName(directory);
                if (name.Equals("il2cpp_data", StringComparison.OrdinalIgnoreCase))
                    return NormalizeTargetDirectory(directory);
            }

            foreach (var directory in EnumerateDirectoriesSafe(installPath))
            {
                var name = Path.GetFileName(directory);
                if (name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                    return NormalizeTargetDirectory(Path.Combine(directory, "Managed"));
            }
        }

        return NormalizeTargetDirectory(installPath);
    }

    internal static bool IsGodotMod(Mod mod) =>
        mod.Format.Equals("PCK", StringComparison.OrdinalIgnoreCase)
        || mod.ModType.Contains("Godot", StringComparison.OrdinalIgnoreCase)
        || mod.ModType.Contains("mods-unpacked", StringComparison.OrdinalIgnoreCase);

    internal static bool IsUnrealDeploymentFile(string path) =>
        UnrealDeploymentExtensions.Contains(Path.GetExtension(path));

    public string FindPakDirectory(string installPath) => ResolvePakDirectory(installPath);

    internal static string ResolvePakDirectory(string installPath)
    {
        if (Directory.Exists(installPath))
        {
            foreach (var existingModsDirectory in Directory.EnumerateDirectories(
                         installPath,
                         "~mods",
                         SearchOption.AllDirectories))
            {
                var parent = Path.GetDirectoryName(existingModsDirectory);
                if (!string.IsNullOrWhiteSpace(parent)
                    && Path.GetFileName(parent).Equals("Paks", StringComparison.OrdinalIgnoreCase))
                {
                    return NormalizeTargetDirectory(existingModsDirectory);
                }
            }

            foreach (var directory in EnumerateDirectoriesSafe(installPath))
            {
                var relative = Path.GetRelativePath(installPath, directory);
                var segments = relative.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 3
                    && segments[^3].Equals("Content", StringComparison.OrdinalIgnoreCase)
                    && segments[^2].Equals("Paks", StringComparison.OrdinalIgnoreCase))
                {
                    return NormalizeTargetDirectory(Path.Combine(directory, "~mods"));
                }
            }

            var contentPaks = Directory.EnumerateDirectories(installPath, "Paks", SearchOption.AllDirectories)
                .FirstOrDefault(path =>
                    Path.GetDirectoryName(path)?.EndsWith(
                        "Content",
                        StringComparison.OrdinalIgnoreCase) == true);
            if (contentPaks is not null)
                return NormalizeTargetDirectory(Path.Combine(contentPaks, "~mods"));
        }

        return NormalizeTargetDirectory(
            Path.Combine(installPath, "Content", "Paks", "~mods"));
    }

    private static string NormalizeTargetDirectory(string targetDirectory)
    {
        var fullPath = Path.GetFullPath(targetDirectory);
        var directory = fullPath.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);

        for (var parent = Path.GetDirectoryName(directory);
             !string.IsNullOrWhiteSpace(parent)
             && Path.GetFileName(directory).Equals("~mods", StringComparison.OrdinalIgnoreCase)
             && Path.GetFileName(parent).Equals("~mods", StringComparison.OrdinalIgnoreCase);
             parent = Path.GetDirectoryName(directory))
        {
            directory = parent;
        }

        if (Path.GetFileName(directory).Equals("Paks", StringComparison.OrdinalIgnoreCase))
            directory = Path.Combine(directory, "~mods");

        return directory;
    }

    private static bool HasSameSize(string source, string destination)
    {
        try
        {
            return new FileInfo(source).Length == new FileInfo(destination).Length;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private GodotArchiveMetadata InspectGodotArchive(string archivePath)
    {
        if (Path.GetExtension(archivePath).Equals(".pck", StringComparison.OrdinalIgnoreCase))
            return new GodotArchiveMetadata(false, false, string.Empty);

        try
        {
            using IArchive archive = Path.GetExtension(archivePath).ToLowerInvariant() switch
            {
                ".rar" => RarArchive.OpenArchive(archivePath),
                ".7z" => SevenZipArchive.OpenArchive(archivePath),
                _ => ZipArchive.OpenArchive(archivePath)
            };
            var entries = archive.Entries.Where(entry => !entry.IsDirectory).ToArray();
            var manifestEntry = entries.FirstOrDefault(entry =>
                entry.Key?.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase) == true
                || entry.Key?.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) == true);
            var manifest = string.Empty;
            if (manifestEntry is not null)
            {
                using var stream = manifestEntry.OpenEntryStream();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                manifest = reader.ReadToEnd();
                if (manifest.Length > 1 * 1024 * 1024)
                    manifest = manifest[..(1 * 1024 * 1024)];
            }
            var hasModsUnpacked = entries.Any(entry =>
                entry.Key?.Contains("mods-unpacked", StringComparison.OrdinalIgnoreCase) == true);
            var hasGodotFiles = manifestEntry is not null
                || hasModsUnpacked
                || entries.Any(entry =>
                    entry.Key?.EndsWith(".pck", StringComparison.OrdinalIgnoreCase) == true
                    || entry.Key?.EndsWith(".gd", StringComparison.OrdinalIgnoreCase) == true
                    || entry.Key?.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase) == true);
            var manifestPath = string.Empty;
            if (!string.IsNullOrWhiteSpace(manifest))
            {
                var inspectionDirectory = !string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("RELAY_TEST_DATA_ROOT"))
                    ? Path.Combine(_paths.RootDirectory, "_inspection")
                    : Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Relay",
                        "_inspection");
                manifestPath = Path.Combine(
                    inspectionDirectory,
                    Guid.NewGuid().ToString("N") + "-manifest.json");
                Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
                File.WriteAllText(manifestPath, manifest);
            }
            return new GodotArchiveMetadata(hasGodotFiles, hasModsUnpacked, manifestPath);
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or SharpCompress.Common.InvalidFormatException)
        {
            return new GodotArchiveMetadata(false, false, string.Empty);
        }
    }

    private static bool IsConfirmedClean(RelayShieldScanResult result)
    {
        return result.Status.Equals("CLEAN", StringComparison.OrdinalIgnoreCase)
            && result.DetectedThreats.Count == 0
            && !result.WasQuarantined;
    }

    private static string DescribeBepInExCompatibility(
        BepInExModMetadata mod,
        BepInExInstallation installation)
    {
        var error = BepInExInspector.GetCompatibilityError(mod, installation);
        if (error is not null)
            return error;

        var version = installation.Version ?? "wersja nieustalona";
        var runtime = installation.Runtime ?? "runtime nieustalony";
        var architecture = installation.Architecture ?? "architektura nieustalona";
        return $"Wykryto BepInEx {version} · {runtime} · {architecture}; nie wykryto znanych sprzeczności w dostępnych metadanych.";
    }

    private async Task<UnityModRecognition> RecognizeUnityModAsync(
        Game game,
        string installPath,
        UnityModManifest manifest,
        BepInExModMetadata bepInEx,
        MelonLoaderModMetadata melonLoader,
        CancellationToken cancellationToken)
    {
        var hasBepInEx = bepInEx.IsMod;
        var hasMelonLoader = melonLoader.IsMod;
        var manifestContradictsDetectedLoader = manifest.Loader is not null
            && ((hasBepInEx && !manifest.Loader.Equals("BepInEx", StringComparison.OrdinalIgnoreCase))
                || (hasMelonLoader && !manifest.Loader.Equals("MelonLoader", StringComparison.OrdinalIgnoreCase)));
        var requiredLoader = manifest.HasConflictingLoaders
            || manifestContradictsDetectedLoader
            || hasBepInEx == hasMelonLoader
            ? UnityModLoader.Unknown
            : hasBepInEx
                ? UnityModLoader.BepInEx
                : UnityModLoader.MelonLoader;

        var metadataRuntime = hasBepInEx ? bepInEx.Runtime : hasMelonLoader ? melonLoader.Runtime : null;
        var hasRuntimeConflict = manifest.HasConflictingRuntimes
            || (metadataRuntime is not null
                && manifest.Runtime is not null
                && !metadataRuntime.Equals(manifest.Runtime, StringComparison.OrdinalIgnoreCase))
            || (hasBepInEx
                && bepInEx.MetadataError?.Contains("runtime", StringComparison.OrdinalIgnoreCase) == true)
            || (hasMelonLoader
                && melonLoader.MetadataError?.Contains("runtime", StringComparison.OrdinalIgnoreCase) == true);
        var runtimeText = hasRuntimeConflict ? null : metadataRuntime ?? manifest.Runtime;
        var runtime = runtimeText switch
        {
            "Mono" => UnityModRuntime.Mono,
            "IL2CPP" => UnityModRuntime.IL2CPP,
            _ => UnityModRuntime.Unknown
        };

        var gameCompatibility = manifest.Game is null
            ? UnityModCompatibility.Unknown
            : UnityModManifestInspector.IsTargetGame(manifest.Game, game)
                ? UnityModCompatibility.Compatible
                : UnityModCompatibility.Incompatible;

        EngineDetectionResult? engine = null;
        if (_engineDetector is not null
            && (runtime != UnityModRuntime.Unknown || manifest.Game is not null))
        {
            engine = await _engineDetector.DetectAsync(installPath, cancellationToken);
        }

        if (engine is not null)
        {
            if (!engine.Status.Equals("UN", StringComparison.OrdinalIgnoreCase)
                && !engine.EngineName.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                && !engine.EngineName.Equals("Nieznany", StringComparison.OrdinalIgnoreCase))
            {
                gameCompatibility = UnityModCompatibility.Incompatible;
            }
            else if (runtime != UnityModRuntime.Unknown && engine.UnityRuntime is "Mono" or "IL2CPP")
            {
                if (!runtime.ToString().Equals(engine.UnityRuntime, StringComparison.OrdinalIgnoreCase))
                    gameCompatibility = UnityModCompatibility.Incompatible;
            }
            else if (gameCompatibility == UnityModCompatibility.Compatible)
            {
                gameCompatibility = UnityModCompatibility.Unknown;
            }
        }
        else if (gameCompatibility == UnityModCompatibility.Compatible)
        {
            gameCompatibility = UnityModCompatibility.Unknown;
        }

        var targetFiles = requiredLoader switch
        {
            UnityModLoader.BepInEx => bepInEx.Files.Select(file => file.DestinationRelativePath),
            UnityModLoader.MelonLoader => melonLoader.Files.Select(file => file.DestinationRelativePath),
            _ => []
        };
        var targetPaths = targetFiles
            .Select(Path.GetDirectoryName)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(Path.Combine(installPath, path!)))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
        var gameRuntime = engine?.UnityRuntime switch
        {
            "Mono" => UnityModRuntime.Mono,
            "IL2CPP" => UnityModRuntime.IL2CPP,
            _ => UnityModRuntime.Unknown
        };

        return new UnityModRecognition
        {
            RequiredLoader = requiredLoader,
            GameCompatibility = gameCompatibility,
            Runtime = runtime,
            GameRuntime = gameRuntime,
            TargetGame = manifest.Game,
            TargetInstallPaths = targetPaths,
            MetadataWarning = manifest.MetadataError
        };
    }

    private static string? GetUnityRecognitionMessage(
        UnityModRecognition? recognition,
        Game game)
    {
        if (recognition is null)
            return null;
        var messages = new List<string>();
        if (recognition.MetadataWarning is not null)
            messages.Add(recognition.MetadataWarning);
        if (recognition.TargetGame is not null
            && !UnityModManifestInspector.IsTargetGame(recognition.TargetGame, game))
            messages.Add($"Manifest moda wskazuje grę „{recognition.TargetGame}”, a wybrano „{game.Name}”.");
        if (recognition.Runtime != UnityModRuntime.Unknown
            && recognition.GameRuntime != UnityModRuntime.Unknown
            && recognition.Runtime != recognition.GameRuntime)
        {
            messages.Add($"Mod wymaga Unity {recognition.Runtime}, a wybrana gra używa {recognition.GameRuntime}.");
        }
        if (recognition.GameCompatibility == UnityModCompatibility.Incompatible && messages.Count == 0)
            messages.Add("Nie potwierdzono zgodności moda z wybraną grą Unity.");
        return messages.Count == 0 ? null : string.Join(Environment.NewLine, messages);
    }

    private async Task<string?> GetUnityGameCompatibilityErrorAsync(
        Game game,
        string? requiredRuntime,
        string? requiredArchitecture,
        CancellationToken cancellationToken)
    {
        if (_engineDetector is null)
            return null;

        var engine = await _engineDetector.DetectAsync(game.InstallPath, cancellationToken);
        if (!engine.Status.Equals("UN", StringComparison.OrdinalIgnoreCase))
            return $"Nie potwierdzono gry Unity (status {engine.Status}); wdrożenie moda zostało wstrzymane.";

        if (requiredRuntime is "Mono" or "IL2CPP")
        {
            if (engine.UnityRuntime is not ("Mono" or "IL2CPP"))
                return "Nie potwierdzono runtime'u Unity wymaganego przez mod.";
            if (!requiredRuntime.Equals(engine.UnityRuntime, StringComparison.OrdinalIgnoreCase))
                return $"Mod wymaga {requiredRuntime}, a gra działa na {engine.UnityRuntime}.";
        }

        if (requiredArchitecture is "x86" or "x64")
        {
            if (engine.Architecture is not ("x86" or "x64"))
                return "Nie potwierdzono architektury gry wymaganej przez mod.";
            if (!requiredArchitecture.Equals(engine.Architecture, StringComparison.OrdinalIgnoreCase))
                return $"Mod wymaga architektury {requiredArchitecture}, a gra ma {engine.Architecture}.";
        }

        return null;
    }

    private static ModImportResult UnityCompatibilityFailure(
        Mod mod,
        string archivePath,
        string message) =>
        new()
        {
            Name = mod.Name,
            ArchivePath = archivePath,
            ArchiveSize = mod.ArchiveSize,
            Format = mod.Format,
            ModType = mod.ModType,
            Status = "BŁĄD",
            ErrorMessage = message,
            CompatibilityMessage = message,
            CopiedFiles = [],
            BackupFiles = []
        };

    private static bool IsThreatOutcome(RelayShieldScanResult result)
    {
        return result.Status.Equals("THREAT_FOUND", StringComparison.OrdinalIgnoreCase)
            || result.Status.Equals("QUARANTINE", StringComparison.OrdinalIgnoreCase)
            || result.DetectedThreats.Count > 0
            || result.WasQuarantined;
    }

    private static string BuildShieldBlockMessage(
        string targetDescription,
        RelayShieldScanResult result)
    {
        if (result.Status.Equals("THREAT_FOUND", StringComparison.OrdinalIgnoreCase)
            || result.Status.Equals("QUARANTINE", StringComparison.OrdinalIgnoreCase)
            || result.DetectedThreats.Count > 0
            || result.WasQuarantined)
        {
            return $"SHIELD wykrył zagrożenie w {targetDescription}. Dodanie moda zostało przerwane.";
        }

        if (result.Status.Equals("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase))
            return "SHIELD nie uzyskał wymaganych uprawnień do skanowania. Dodanie moda zostało wstrzymane.";

        if (result.Status.Equals("INTERRUPTED", StringComparison.OrdinalIgnoreCase))
            return "Skanowanie SHIELD zostało przerwane. Dodanie moda zostało wstrzymane.";

        return $"SHIELD nie potwierdził bezpiecznego wyniku dla {targetDescription}. Dodanie moda zostało wstrzymane.";
    }

    internal sealed class NestedArchiveExtractionBudget
    {
        private readonly long _maximumExpandedBytes;
        private readonly int _maximumEntries;
        private long _declaredBytes;
        private long _writtenBytes;
        private int _entries;

        public NestedArchiveExtractionBudget(
            long maximumExpandedBytes = 4L * 1024 * 1024 * 1024,
            int maximumEntries = 100_000)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumExpandedBytes);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumEntries);
            _maximumExpandedBytes = maximumExpandedBytes;
            _maximumEntries = maximumEntries;
        }

        public void AddEntry(long declaredBytes)
        {
            if (declaredBytes < 0
                || _entries >= _maximumEntries
                || declaredBytes > _maximumExpandedBytes - _declaredBytes)
            {
                throw new InvalidDataException("Zagnieżdżone archiwa przekraczają łączny limit danych lub plików.");
            }

            _entries++;
            _declaredBytes += declaredBytes;
        }

        public void RecordWrittenBytes(int count)
        {
            if (count < 0 || count > _maximumExpandedBytes - _writtenBytes)
                throw new InvalidDataException("Zagnieżdżone archiwa przekraczają łączny limit rozpakowanych danych.");

            _writtenBytes += count;
        }
    }

    private static async Task ExtractArchiveAsync(
        string archivePath,
        string destination,
        CancellationToken cancellationToken,
        NestedArchiveExtractionBudget? nestedBudget = null)
    {
        await Task.Run(() =>
        {
            const long maximumArchiveBytes = 4L * 1024 * 1024 * 1024;
            const long maximumEntryBytes = 2L * 1024 * 1024 * 1024;
            const int maximumEntryCount = 100_000;
            const double maximumExpansionRatio = 200d;

            using var sourceDirectoryLease = PinFileParent(archivePath);
            EnsureNoReparsePoints(Path.GetDirectoryName(Path.GetFullPath(archivePath))!, archivePath);
            using IArchive archive = Path.GetExtension(archivePath).ToLowerInvariant() switch
            {
                ".rar" => RarArchive.OpenArchive(archivePath),
                ".7z" => SevenZipArchive.OpenArchive(archivePath),
                _ => ZipArchive.OpenArchive(archivePath)
            };
            var destinationFullPath = Path.GetFullPath(destination)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            using var extractionLease = PinFileParent(
                Path.Combine(destinationFullPath, ".relay-extraction"), createDirectories: true);
            var archiveEntries = archive.Entries
                .Where(entry => !entry.IsDirectory)
                .Take(maximumEntryCount + 1)
                .ToArray();
            if (archiveEntries.Length > maximumEntryCount)
                throw new InvalidDataException("Archiwum zawiera zbyt wiele plików.");

            var archiveSize = new FileInfo(archivePath).Length;
            var buffer = new byte[81920];
            long extractedBytes = 0;
            foreach (var entry in archiveEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entryName = entry.Key?.Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(entryName))
                    throw new InvalidDataException("Aplikacja odrzuciła wpis archiwum bez nazwy.");

                var destinationPath = Path.GetFullPath(
                    Path.Combine(destinationFullPath, entryName));
                EnsureNoReparsePoints(destinationFullPath, destinationPath);

                var entrySize = entry.Size;
                if (entrySize is < 0 or > maximumEntryBytes)
                    throw new InvalidDataException("Pojedynczy plik archiwum przekracza dozwolony rozmiar.");
                nestedBudget?.AddEntry(entrySize);
                extractedBytes += entrySize;
                if (extractedBytes > maximumArchiveBytes)
                    throw new InvalidDataException("Rozpakowane dane przekraczają dozwolony limit.");
                if (archiveSize > 0
                    && extractedBytes / (double)archiveSize > maximumExpansionRatio)
                    throw new InvalidDataException("Wykryto podejrzany współczynnik rozpakowania (ZIP Bomb).");

                using var directoryLease = PinFileParent(destinationPath, createDirectories: true);
                EnsureNoReparsePoints(destinationFullPath, destinationPath);
                using var source = entry.OpenEntryStream();
                using var target = new FileStream(
                    destinationPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None);
                var remaining = entrySize;
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (count > remaining)
                        throw new InvalidDataException("Strumień archiwum przekroczył deklarowany rozmiar.");
                    nestedBudget?.RecordWrittenBytes(count);
                    target.Write(buffer, 0, count);
                    remaining -= count;
                }
                if (remaining != 0)
                    throw new InvalidDataException("Strumień archiwum zakończył się przedwcześnie.");
            }
        }, cancellationToken);
    }

    internal static Task ExtractNestedArchivesAsync(
        string workDirectory,
        CancellationToken cancellationToken) =>
        ExtractNestedArchivesAsync(
            workDirectory,
            cancellationToken,
            new NestedArchiveExtractionBudget());

    internal static async Task ExtractNestedArchivesAsync(
        string workDirectory,
        CancellationToken cancellationToken,
        NestedArchiveExtractionBudget budget)
    {
        var nestedArchiveExtensions = new[] { ".zip", ".rar", ".7z" };
        var pending = new Queue<(string Path, int Depth)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var createdDirectories = new List<string>();

        foreach (var archive in Directory.Exists(workDirectory)
                     ? Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories)
                         .Where(path => nestedArchiveExtensions.Contains(
                             Path.GetExtension(path),
                             StringComparer.OrdinalIgnoreCase))
                     : [])
        {
            pending.Enqueue((archive, 0));
        }

        while (pending.Count > 0)
        {
            var (nestedArchive, depth) = pending.Dequeue();
            cancellationToken.ThrowIfCancellationRequested();
            if (depth >= 3 || !visited.Add(nestedArchive) || !File.Exists(nestedArchive))
                continue;

            var destination = Path.Combine(
                workDirectory,
                "_nested",
                Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(destination);
            createdDirectories.Add(destination);
            try
            {
                await ExtractArchiveAsync(nestedArchive, destination, cancellationToken, budget);
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or SharpCompress.Common.InvalidFormatException)
            {
                Directory.Delete(destination, recursive: true);
                createdDirectories.Remove(destination);
                continue;
            }
            catch
            {
                for (var index = createdDirectories.Count - 1; index >= 0; index--)
                    if (Directory.Exists(createdDirectories[index]))
                        Directory.Delete(createdDirectories[index], recursive: true);
                throw;
            }

            foreach (var archive in Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
                         .Where(path => nestedArchiveExtensions.Contains(
                             Path.GetExtension(path),
                             StringComparer.OrdinalIgnoreCase)))
            {
                pending.Enqueue((archive, depth + 1));
            }
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesSafe(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[] children;
            try
            {
                children = Directory.GetDirectories(directory);
            }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }

            foreach (var child in children)
            {
                yield return child;
                pending.Push(child);
            }
        }
    }

    private static string SanitizeFolderName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(character =>
            invalid.Contains(character) ? '_' : character).ToArray();
        var result = new string(chars).Trim();
        if (string.IsNullOrWhiteSpace(result))
            result = "Bez nazwy";
        return result.Length <= 120 ? result : result[..120];
    }

    private static string CreateUniqueDirectory(string parent, string name)
    {
        var candidate = Path.Combine(parent, name);
        if (!Directory.Exists(candidate))
        {
            Directory.CreateDirectory(candidate);
            return candidate;
        }

        for (var index = 2; index < 10000; index++)
        {
            candidate = Path.Combine(parent, $"{name} ({index})");
            if (!Directory.Exists(candidate))
            {
                Directory.CreateDirectory(candidate);
                return candidate;
            }
        }
        throw new IOException("Nie udało się utworzyć unikalnego folderu moda.");
    }

}
