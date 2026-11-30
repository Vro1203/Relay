using Relay.Core.Interfaces;
using Relay.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using System.Text.Json;
using System.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Relay.Infrastructure.Storage;

public sealed class ModLibraryService : IModLibraryService
{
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
        Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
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

    public ModLibraryService(
        AppDataPaths? paths = null,
        IModWarehouseService? warehouse = null,
        IRelayShieldService? relayShield = null)
    {
        _paths = paths ?? new AppDataPaths();
        _warehouse = warehouse ?? new ModWarehouseService(_paths);
        _relayShield = relayShield ?? new RelayShieldService(_paths);
    }

    private sealed record GodotArchiveMetadata(bool IsGodotMod, bool HasModsUnpacked, string ManifestPath);

    public async Task<ModImportResult> ImportAsync(
        Guid gameId,
        string gameName,
        string installPath,
        string archivePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameName);
        ArgumentException.ThrowIfNullOrWhiteSpace(installPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("Nie znaleziono archiwum moda.", archivePath);

        cancellationToken.ThrowIfCancellationRequested();
        var shieldStatus = await _relayShield.GetStatusAsync(cancellationToken);
        if (!shieldStatus.IsAvailable
            || string.IsNullOrWhiteSpace(shieldStatus.MpCmdRunPath)
            || !shieldStatus.IsEnabled)
        {
            throw new InvalidOperationException(
                "Microsoft Defender Shield Relay 8.0 jest niedostępny. Dodanie moda zostało wstrzymane.");
        }

        var modId = Guid.NewGuid();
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

        var tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "Relay",
            "Shield",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        _relayShield.ReportProgress(
            58,
            "SHIELD",
            "Bezpieczne rozpakowywanie archiwum.");
        RelayShieldScanResult folderScan;
        try
        {
            if (!Path.GetExtension(archivePath).Equals(".pck", StringComparison.OrdinalIgnoreCase))
                await ExtractArchiveAsync(archivePath, tempDirectory, cancellationToken);
            else
            {
                var tempPck = Path.Combine(tempDirectory, Path.GetFileName(archivePath));
                await Task.Run(() => File.Copy(archivePath, tempPck, overwrite: false), cancellationToken);
            }

            folderScan = await _relayShield.ScanAsync(tempDirectory, cancellationToken, gameId, modId);
            if (!IsConfirmedClean(folderScan))
            {
                if (IsThreatOutcome(folderScan))
                {
                    throw new RelayShieldThreatException(
                        BuildShieldBlockMessage("rozpakowaną zawartość", folderScan),
                        folderScan,
                        Path.GetFileNameWithoutExtension(archivePath));
                }
                throw new InvalidOperationException(
                    BuildShieldBlockMessage("rozpakowaną zawartość", folderScan));
            }
        }
        finally
        {
            await Task.Run(() =>
            {
                try
                {
                    if (Directory.Exists(tempDirectory))
                        Directory.Delete(tempDirectory, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }, CancellationToken.None);
        }

        _relayShield.ReportProgress(
            92,
            "SHIELD",
            "Wynik bezpieczny. Umieszczanie moda w magazynie.");

        var archiveName = Path.GetFileName(archivePath);
        var modName = Path.GetFileNameWithoutExtension(archiveName);
        var game = new Game
        {
            Id = gameId,
            Name = gameName,
            InstallPath = installPath
        };
        var mod = new Mod
        {
            Id = modId,
            GameId = gameId,
            Name = modName,
            ArchiveSize = new FileInfo(archivePath).Length,
            Format = Path.GetExtension(archiveName).TrimStart('.').ToUpperInvariant(),
            Status = "NIEZAINSTALOWANY"
        };
        var storedArchivePath = await _warehouse.StoreArchiveAsync(game, mod, archivePath, cancellationToken);
        var modDirectory = Path.GetDirectoryName(storedArchivePath)!;

        var workDirectory = Path.Combine(modDirectory, "_work");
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
                ArchiveScan = archiveScan,
                ExtractedScan = folderScan
            };
        }

        var godotArchiveMetadata = InspectGodotArchive(archivePath);
        if (!godotArchiveMetadata.IsGodotMod)
        {
            await ExtractArchiveAsync(archivePath, workDirectory, cancellationToken);
            await ExtractNestedArchivesAsync(workDirectory, cancellationToken);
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
        var modType = !string.IsNullOrWhiteSpace(godotManifest)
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
            ArchiveScan = archiveScan,
            ExtractedScan = folderScan
        };
    }

    public async Task<ModImportResult> InstallAsync(
        Mod mod,
        string installPath,
        string? targetDirectory = null,
        CancellationToken cancellationToken = default)
    {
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

        var modDirectory = Path.GetDirectoryName(mod.ArchivePath)!;
        var isGodotMod = mod.Format.Equals("PCK", StringComparison.OrdinalIgnoreCase)
            || mod.ModType.Contains("Godot", StringComparison.OrdinalIgnoreCase)
            || mod.ModType.Contains("mods-unpacked", StringComparison.OrdinalIgnoreCase);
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
                    ArchivePath = mod.ArchivePath,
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
            Directory.CreateDirectory(godotTarget);
            var destination = Path.Combine(godotTarget, Path.GetFileName(mod.ArchivePath));
            var zipCopiedFiles = new List<string>();
            var zipBackupFiles = new List<string>();
            var zipDeploymentFiles = new List<ModDeploymentFile>();
            await BackupAndCopyAsync(mod.ArchivePath, destination, modDirectory,
                zipCopiedFiles, zipBackupFiles, zipDeploymentFiles, cancellationToken);
            var enrichedZipDeployments = await EnrichAndPersistDeploymentsAsync(
                mod, zipDeploymentFiles, cancellationToken);
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = mod.ArchivePath,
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

        var workDirectory = Path.Combine(modDirectory, "_work");
        if (!Directory.Exists(workDirectory))
            await ExtractArchiveAsync(mod.ArchivePath, workDirectory, cancellationToken);
        await ExtractNestedArchivesAsync(workDirectory, cancellationToken);
        if (isGodotMod)
        {
            if (mod.ModType.Equals("Godot Mod Loader", StringComparison.OrdinalIgnoreCase)
                && DetectGodotModLoader(installPath) == GodotModLoaderStatus.BrakPotwierdzenia)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = mod.ArchivePath,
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
            Directory.CreateDirectory(godotTarget);
            var godotCopiedFiles = new List<string>();
            var godotBackupFiles = new List<string>();
            var godotDeploymentFiles = new List<ModDeploymentFile>();

            if (mod.Format.Equals("PCK", StringComparison.OrdinalIgnoreCase))
            {
                var destination = ResolveGodotPckDestination(godotTarget, mod.ArchivePath);
                await BackupAndCopyAsync(mod.ArchivePath, destination, modDirectory, godotCopiedFiles, godotBackupFiles, godotDeploymentFiles, cancellationToken);
            }
            else
            {
                var pckSources = Directory.Exists(workDirectory)
                    ? Directory.EnumerateFiles(workDirectory, "*.pck", SearchOption.AllDirectories).ToArray()
                    : [];
                foreach (var source in pckSources)
                {
                    var destination = ResolveGodotPckDestination(godotTarget, source);
                    await BackupAndCopyAsync(source, destination, modDirectory, godotCopiedFiles, godotBackupFiles, godotDeploymentFiles, cancellationToken);
                }

                var manifest = FindGodotManifest(workDirectory);
                var modFolder = manifest is not null
                    ? Path.GetDirectoryName(manifest)
                    : Directory.EnumerateDirectories(workDirectory, "mods-unpacked", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(modFolder))
                {
                    await CopyGodotModFolderAsync(modFolder, godotTarget, mod.Name, modDirectory,
                        godotCopiedFiles, godotBackupFiles, godotDeploymentFiles, cancellationToken);
                }
            }

            if (godotCopiedFiles.Count == 0)
            {
                return new ModImportResult
                {
                    Name = mod.Name,
                    ArchivePath = mod.ArchivePath,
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
                ArchivePath = mod.ArchivePath,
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

        var supportedExtensions = new[] { ".pak", ".ucas", ".utoc", ".sig" };
        var sources = Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories)
            .Where(path => supportedExtensions.Contains(
                Path.GetExtension(path),
                StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (sources.Length == 0)
        {
            return new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = mod.ArchivePath,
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
        Directory.CreateDirectory(resolvedTarget);
        var copiedFiles = new List<string>();
        var backupFiles = new List<string>();
        var deploymentFiles = new List<ModDeploymentFile>();
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.Combine(resolvedTarget, Path.GetFileName(source));
            await BackupAndCopyAsync(source, destination, modDirectory,
                copiedFiles, backupFiles, deploymentFiles, cancellationToken);
        }

        var enrichedDeployments = await EnrichAndPersistDeploymentsAsync(
            mod, deploymentFiles, cancellationToken);
        return new ModImportResult
        {
            Name = mod.Name,
            ArchivePath = mod.ArchivePath,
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

    public async Task<ModVerificationResult> VerifyAsync(
        Mod mod,
        string installPath,
        CancellationToken cancellationToken = default)
    {
        var repaired = new List<string>();
        try
        {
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
                if (string.Equals(deployed.Method, "COPY", StringComparison.OrdinalIgnoreCase))
                {
                    var copySource = FindVerificationSource(mod, deployed.DestinationPath);
                    if (copySource is null ||
                        !await FilesAreSameAsync(copySource, deployed.DestinationPath, cancellationToken))
                        needsRepair = true;
                }
            }

            if (needsRepair)
            {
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

    private async Task<IReadOnlyList<ModDeploymentFile>> EnrichAndPersistDeploymentsAsync(
        Mod mod,
        IReadOnlyList<ModDeploymentFile> deployments,
        CancellationToken cancellationToken)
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

        await PersistRegistryAsync(result, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureRegistryTableAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction();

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
                    Method = excluded.Method,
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
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureRegistryTableAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM DeploymentRegistry WHERE ModId = $modId;";
        command.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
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
        await using var connection = new SqliteConnection(connectionString);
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

    public async Task<ModImportResult> DisableAsync(
        Mod mod,
        CancellationToken cancellationToken = default)
    {
        var backupFiles = ParseList(mod.BackupFilesJson);
        var copiedFiles = ParseList(mod.CopiedFilesJson);
        var registry = await LoadRegistryAsync(mod, cancellationToken);
        var deployments = registry.Count > 0
            ? registry
            : ParseDeploymentFiles(mod.DeploymentFilesJson);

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

        var removed = new List<string>();
        var warnings = new List<string>();

        foreach (var deployment in deployments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = deployment.DestinationPath;
            if (!File.Exists(destination))
                continue;

            var safeToRemove = false;
            if (!string.IsNullOrWhiteSpace(deployment.SourcePath) &&
                !string.IsNullOrWhiteSpace(deployment.Sha256))
            {
                var currentHash = await CalculateSha256Async(destination, cancellationToken);
                if (currentHash.Equals(deployment.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(deployment.Method, "COPY", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(deployment.Method, "HARDLINK", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(deployment.Method, "UNCHANGED", StringComparison.OrdinalIgnoreCase)))
                {
                    safeToRemove = string.Equals(deployment.Method, "COPY",
                                         StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(deployment.Method, "UNCHANGED",
                                         StringComparison.OrdinalIgnoreCase)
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
                if (source is not null)
                {
                    safeToRemove = await FilesAreSameAsync(source, destination, cancellationToken);
                    if (safeToRemove &&
                        string.Equals(deployment.Method, "HARDLINK", StringComparison.OrdinalIgnoreCase))
                        safeToRemove = OperatingSystem.IsWindows() && AreHardlinks(source, destination);
                }
            }

            if (!safeToRemove)
            {
                warnings.Add($"{deployment.FileName}: plik został zmieniony, zastąpiony lub nie można potwierdzić jego pochodzenia.");
                continue;
            }

            await Task.Run(() => File.Delete(destination), cancellationToken);
            removed.Add(destination);

            var backup = backupFiles.FirstOrDefault(path =>
                Path.GetFileName(path).EndsWith(
                    "-" + Path.GetFileName(destination),
                    StringComparison.OrdinalIgnoreCase));
            if (backup is not null && File.Exists(backup))
            {
                var targetDirectory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrWhiteSpace(targetDirectory) && Directory.Exists(targetDirectory))
                    await Task.Run(() => File.Copy(backup, destination, overwrite: true), cancellationToken);
            }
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

        var modDirectory = Path.GetDirectoryName(mod.ArchivePath);
        if (string.IsNullOrWhiteSpace(modDirectory))
            return null;
        var workDirectory = Path.Combine(modDirectory, "_work");
        if (!Directory.Exists(workDirectory))
            return null;
        var fileName = Path.GetFileName(destinationPath);
        return Directory.EnumerateFiles(workDirectory, "*", SearchOption.AllDirectories)
            .FirstOrDefault(path => Path.GetFileName(path).Equals(fileName, StringComparison.OrdinalIgnoreCase));
    }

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

    private static async Task BackupAndCopyAsync(
        string source,
        string destination,
        string modDirectory,
        List<string> copiedFiles,
        List<string> backupFiles,
        List<ModDeploymentFile> deploymentFiles,
        CancellationToken cancellationToken)
    {
        if (await FilesAreSameAsync(source, destination, cancellationToken))
        {
            copiedFiles.Add(destination);
            deploymentFiles.Add(new ModDeploymentFile
            {
                DestinationPath = destination,
                Method = "UNCHANGED"
            });
            return;
        }

        if (File.Exists(destination))
        {
            var backupDirectory = Path.Combine(modDirectory, "backups");
            Directory.CreateDirectory(backupDirectory);
            var backupPath = Path.Combine(
                backupDirectory,
                $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}-{Path.GetFileName(destination)}");
            await Task.Run(() => File.Copy(destination, backupPath, overwrite: false), cancellationToken);
            backupFiles.Add(backupPath);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string deployed;
        try
        {
            deployed = await TryDeployFileAsync(source, destination, cancellationToken);
        }
        catch (Exception)
        {
            if (File.Exists(destination))
                await Task.Run(() => File.Delete(destination), cancellationToken);
            if (backupFiles.Count > 0)
            {
                var latestBackup = backupFiles[^1];
                if (File.Exists(latestBackup))
                    await Task.Run(() => File.Copy(latestBackup, destination, overwrite: true), cancellationToken);
            }
            throw;
        }
        copiedFiles.Add(destination);
        deploymentFiles.Add(new ModDeploymentFile
        {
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
        CancellationToken cancellationToken)
    {
        if (ShouldUseCopy(source, destination))
            return await CopyFileAsync(source, destination, cancellationToken);

        try
        {
            var sameVolume = string.Equals(
                Path.GetPathRoot(source),
                Path.GetPathRoot(destination),
                StringComparison.OrdinalIgnoreCase);
            if (sameVolume && OperatingSystem.IsWindows())
            {
                await Task.Run(() =>
                {
                    if (File.Exists(destination))
                        File.Delete(destination);
                    if (!CreateHardLinkW(destination, source, IntPtr.Zero))
                    {
                        var error = Marshal.GetLastWin32Error();
                        throw new IOException($"CreateHardLinkW failed with error {error}.");
                    }
                }, cancellationToken);
                return "HARDLINK";
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return await CopyFileAsync(source, destination, cancellationToken);
    }

    private static async Task<string> CopyFileAsync(
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        if (File.Exists(destination))
            await Task.Run(() => File.Delete(destination), cancellationToken);
        await Task.Run(() => File.Copy(source, destination, overwrite: false), cancellationToken);
        return "COPY";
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

    private static async Task CopyGodotModFolderAsync(
        string sourceFolder,
        string targetDirectory,
        string modName,
        string modDirectory,
        List<string> copiedFiles,
        List<string> backupFiles,
        List<ModDeploymentFile> deploymentFiles,
        CancellationToken cancellationToken)
    {
        var destinationRoot = Path.Combine(targetDirectory, SanitizeFolderName(modName));
        Directory.CreateDirectory(destinationRoot);
        foreach (var source in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories)
                     .Where(path => !Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                         && !Path.GetExtension(path).Equals(".rar", StringComparison.OrdinalIgnoreCase)
                         && !Path.GetExtension(path).Equals(".7z", StringComparison.OrdinalIgnoreCase)
                         && !Path.GetExtension(path).Equals(".pck", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceFolder, source);
            var destination = Path.Combine(destinationRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await BackupAndCopyAsync(source, destination, modDirectory,
                copiedFiles, backupFiles, deploymentFiles, cancellationToken);
        }
    }

    public string FindPakDirectory(string installPath)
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

    private static GodotArchiveMetadata InspectGodotArchive(string archivePath)
    {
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
                manifestPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Relay",
                    "_inspection",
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

    private static async Task ExtractArchiveAsync(
        string archivePath,
        string destination,
        CancellationToken cancellationToken)
    {
        await Task.Run(() =>
        {
            const long maximumArchiveBytes = 4L * 1024 * 1024 * 1024;
            const long maximumEntryBytes = 2L * 1024 * 1024 * 1024;
            const int maximumEntryCount = 100_000;
            const double maximumExpansionRatio = 200d;

            using IArchive archive = Path.GetExtension(archivePath).ToLowerInvariant() switch
            {
                ".rar" => RarArchive.OpenArchive(archivePath),
                ".7z" => SevenZipArchive.OpenArchive(archivePath),
                _ => ZipArchive.OpenArchive(archivePath)
            };
            var destinationFullPath = Path.GetFullPath(destination)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(destinationFullPath);

            var archiveEntries = archive.Entries
                .Where(entry => !entry.IsDirectory)
                .Take(maximumEntryCount + 1)
                .ToArray();
            if (archiveEntries.Length > maximumEntryCount)
                throw new InvalidDataException("Archiwum zawiera zbyt wiele plików.");

            var archiveSize = new FileInfo(archivePath).Length;
            long extractedBytes = 0;
            foreach (var entry in archive.Entries.Where(entry => !entry.IsDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entryName = entry.Key?.Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(entryName))
                    throw new InvalidDataException("Aplikacja odrzuciła wpis archiwum bez nazwy.");

                var destinationPath = Path.GetFullPath(
                    Path.Combine(destinationFullPath, entryName));
                if (!destinationPath.StartsWith(destinationFullPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Wykryto próbę Zip Slip.");

                var entrySize = entry.Size;
                if (entrySize > maximumEntryBytes)
                    throw new InvalidDataException("Pojedynczy plik archiwum przekracza dozwolony rozmiar.");
                extractedBytes += entrySize;
                if (extractedBytes > maximumArchiveBytes)
                    throw new InvalidDataException("Rozpakowane dane przekraczają dozwolony limit.");
                if (archiveSize > 0
                    && extractedBytes / (double)archiveSize > maximumExpansionRatio)
                    throw new InvalidDataException("Wykryto podejrzany współczynnik rozpakowania (ZIP Bomb).");

                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                using var source = entry.OpenEntryStream();
                using var target = new FileStream(
                    destinationPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None);
                source.CopyTo(target, 81920);
            }
        }, cancellationToken);
    }

    private static async Task ExtractNestedArchivesAsync(
        string workDirectory,
        CancellationToken cancellationToken)
    {
        var nestedArchiveExtensions = new[] { ".zip", ".rar", ".7z" };
        var pending = new Queue<(string Path, int Depth)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
            try
            {
                await ExtractArchiveAsync(nestedArchive, destination, cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or SharpCompress.Common.InvalidFormatException)
            {
                continue;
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
