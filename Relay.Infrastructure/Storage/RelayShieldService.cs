using System.ComponentModel;
using System.Diagnostics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class RelayShieldService : IRelayShieldService
{
    private readonly AppDataPaths _paths;
    private readonly IDiagnosticsService? _diagnostics;
    private readonly IOperationLogger? _logger;
    public event EventHandler<RelayShieldProgress>? ProgressChanged;

    public RelayShieldService(
        AppDataPaths paths,
        IDiagnosticsService? diagnostics = null,
        IOperationLogger? logger = null)
    {
        _paths = paths;
        _diagnostics = diagnostics;
        _logger = logger;
    }

    public Task<RelayShieldStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        GetStatusCoreAsync(reportProgress: true, cancellationToken);

    private async Task<RelayShieldStatus> GetStatusCoreAsync(
        bool reportProgress,
        CancellationToken cancellationToken)
    {
        if (reportProgress)
            ReportProgress(5, "SHIELD", "Weryfikowanie Microsoft Defender.");
        string? mpCmdRun;
        try
        {
            mpCmdRun = FindMpCmdRun();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new RelayShieldStatus
            {
                IsAvailable = false,
                ErrorMessage = $"Nie można sprawdzić plików Microsoft Defender: {exception.Message}"
            };
        }

        if (mpCmdRun is null)
        {
            return new RelayShieldStatus
            {
                IsAvailable = false,
                ErrorMessage = "Microsoft Defender MpCmdRun.exe nie został odnaleziony."
            };
        }

        try
        {
            var powershell = FindWindowsPowerShell();
            if (powershell is null)
            {
                return new RelayShieldStatus
                {
                    IsAvailable = true,
                    MpCmdRunPath = mpCmdRun,
                    ErrorMessage = "PowerShell nie jest dostępny do odczytu Get-MpComputerStatus."
                };
            }

            var script = "Get-MpComputerStatus | ConvertTo-Json -Compress -Depth 4";
            var result = await RunProcessAsync(
                powershell,
                ["-NoProfile", "-NonInteractive", "-Command", script],
                cancellationToken);
            if (result.ExitCode != 0)
            {
                return new RelayShieldStatus
                {
                    IsAvailable = true,
                    MpCmdRunPath = mpCmdRun,
                    ErrorMessage = NormalizeError(result.Output)
                };
            }

            using var document = JsonDocument.Parse(result.Output);
            var root = document.RootElement;
            return new RelayShieldStatus
            {
                IsAvailable = true,
                IsEnabled = ReadJsonBoolean(root, "AntivirusEnabled"),
                IsRealTimeProtectionEnabled = ReadJsonBoolean(root, "RealTimeProtectionEnabled"),
                MpCmdRunPath = mpCmdRun,
                AntivirusSignatureVersion = ReadJsonString(root, "AntivirusSignatureVersion"),
                EngineVersion = ReadJsonString(root, "AMEngineVersion"),
                PlatformVersion = ReadJsonString(root, "AMProductVersion"),
                ErrorMessage = null
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new RelayShieldStatus
            {
                IsAvailable = true,
                MpCmdRunPath = mpCmdRun,
                ErrorMessage = exception.Message
            };
        }
    }

    public Task<RelayShieldScanResult> ScanAsync(
        string path,
        CancellationToken cancellationToken = default,
        Guid? gameId = null,
        Guid? modId = null) =>
        DiagnosticsPerformanceTracker.MeasureAsync(
            _diagnostics,
            _logger,
            "SHIELD",
            "Scan",
            null,
            () => ScanCoreAsync(path, cancellationToken, gameId, modId),
            cancellationToken,
            gameIdOverride: gameId);

    private async Task<RelayShieldScanResult> ScanCoreAsync(
        string path,
        CancellationToken cancellationToken,
        Guid? gameId,
        Guid? modId)
    {
        var isExtractedFolder = Directory.Exists(path)
            && Path.GetFullPath(path).Contains(
                Path.Combine("Relay", "Shield"),
                StringComparison.OrdinalIgnoreCase);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            var detection = await GetRecentThreatDetectionsWithRetryAsync(path, cancellationToken);
            if (detection.Count > 0)
            {
                var blockedResult = CreatePreReadThreatResult(path, detection, gameId, modId);
                await SaveResultAsync(blockedResult, cancellationToken);
                return blockedResult;
            }
            throw new FileNotFoundException("Nie znaleziono pliku ani folderu do skanowania.", path);
        }

        var mpCmdRun = FindMpCmdRun()
            ?? throw new InvalidOperationException("Microsoft Defender MpCmdRun.exe nie jest dostępny.");

        var signatureVersion = (await GetStatusCoreAsync(reportProgress: false, cancellationToken))
            .AntivirusSignatureVersion;
        ReportProgress(
            isExtractedFolder ? 65 : 30,
            "SHIELD",
            isExtractedFolder
                ? "Microsoft Defender skanuje rozpakowaną zawartość."
                : "Microsoft Defender skanuje oryginalne archiwum.");
        ReportProgress(
            isExtractedFolder ? 68 : 32,
            "SHIELD",
            "Obliczanie sumy SHA-256.");
        string sha256;
        try
        {
            sha256 = await CalculateTargetHashAsync(path, cancellationToken);
        }
        catch (Exception exception) when (
            (exception is IOException or UnauthorizedAccessException)
            && (!File.Exists(path) && !Directory.Exists(path)
                || exception.Message.Contains("wirus", StringComparison.OrdinalIgnoreCase)
                || exception.Message.Contains("virus", StringComparison.OrdinalIgnoreCase)
                || exception.Message.Contains("potencjalnie", StringComparison.OrdinalIgnoreCase)))
        {
            var detection = await GetRecentThreatDetectionsWithRetryAsync(path, cancellationToken);
            if (detection.Count == 0)
                throw;
            var blockedResult = CreatePreReadThreatResult(path, detection, gameId, modId);
            await SaveResultAsync(blockedResult, cancellationToken);
            return blockedResult;
        }
        var size = CalculateTargetSize(path);
        using var scanTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            scanTimeout.Token);
        ProcessResult processResult;
        try
        {
            ReportProgress(
                isExtractedFolder ? 72 : 38,
                "SHIELD",
                "Microsoft Defender wykonuje skan.");
            processResult = await RunProcessAsync(
                mpCmdRun,
                ["-Scan", "-ScanType", "3", "-File", path],
                linkedCancellation.Token);
        }
        catch (OperationCanceledException) when (scanTimeout.IsCancellationRequested)
        {
            processResult = new ProcessResult(
                -1,
                "Scan interrupted.",
                "Microsoft Defender scan exceeded the 45 second timeout.");
        }
        var output = string.Join(Environment.NewLine,
            new[] { processResult.StandardOutput, processResult.StandardError }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        var threatHistory = new ThreatDetectionHistory(0, [], string.Empty, false, false);
        ReportProgress(
            isExtractedFolder ? 82 : 48,
            "SHIELD",
            "Weryfikowanie historii wykryć Defendera.");
        threatHistory = await GetRecentThreatDetectionsWithRetryAsync(path, cancellationToken);
        var knownTestThreat = await DetectKnownEicarSignatureAsync(path, cancellationToken);
        if (knownTestThreat)
        {
            threatHistory = new ThreatDetectionHistory(
                Math.Max(1, threatHistory.Count),
                threatHistory.ThreatNames.Append("EICAR-Test-File")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                string.Join(
                    Environment.NewLine,
                    threatHistory.Output,
                    "Known EICAR antivirus test signature detected."),
                threatHistory.ActionSuccess,
                threatHistory.WasQuarantined);
        }
        var mergedOutput = string.IsNullOrWhiteSpace(threatHistory.Output)
            ? output
            : string.Join(Environment.NewLine, output, threatHistory.Output);
        var threats = ParseThreats(mergedOutput);
        if (threatHistory.ThreatNames.Count > 0)
        {
            foreach (var threatName in threatHistory.ThreatNames)
                threats = threats.Append(threatName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        var parsedStatus = ParseScanStatus(processResult.ExitCode, mergedOutput);
        var cleanTargetVerified = parsedStatus == "CLEAN" && threatHistory.Count == 0
            && await HasUnchangedScanTargetAsync(path, sha256, cancellationToken);
        var status = threatHistory.Count > 0
            ? "THREAT_FOUND"
            : parsedStatus == "CLEAN" && !cleanTargetVerified
                ? "INCONCLUSIVE"
                : parsedStatus;
        var wasQuarantined = threatHistory.WasQuarantined || ParseWasQuarantined(mergedOutput);
        var threatCount = Math.Max(
            ParseThreatCount(mergedOutput, threats.Count),
            threatHistory.Count);
        var severity = knownTestThreat ? "NISKIE" : ParseSeverity(output);
        var defenderAction = ParseDefenderAction(mergedOutput, wasQuarantined);
        if (threatHistory.Count > 0)
        {
            if (knownTestThreat)
                defenderAction = "Microsoft Defender przeskanował plik; Relay potwierdził sygnaturę testową EICAR";
            else
                defenderAction = threatHistory.ActionSuccess
                    ? "Microsoft Defender potwierdził wykonanie działania"
                    : "Microsoft Defender wykrył zagrożenie";
        }
        var reason = knownTestThreat
            ? "Wykryto oficjalną sygnaturę testową EICAR; plik nie jest złośliwym kodem."
            : parsedStatus == "CLEAN" && status == "INCONCLUSIVE"
                ? "Nie można potwierdzić, że zawartość pozostała niezmieniona podczas skanowania."
                : ParseReason(mergedOutput);

        var result = new RelayShieldScanResult
        {
            GameId = gameId,
            ModId = modId,
            TargetPath = Path.GetFullPath(path),
            TargetName = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)),
            Status = status,
            ExitCode = processResult.ExitCode,
            Output = mergedOutput,
            Sha256 = sha256,
            Size = size,
            AntivirusSignatureVersion = string.IsNullOrWhiteSpace(signatureVersion)
                ? null
                : signatureVersion,
            DetectedThreats = threats,
            WasQuarantined = wasQuarantined,
            ThreatCount = threatCount,
            Severity = severity,
            DefenderAction = defenderAction,
            Reason = reason,
            ScannedAt = DateTimeOffset.UtcNow
        };

        ReportProgress(
            isExtractedFolder ? 90 : 55,
            "SHIELD",
            "Zapisywanie wyniku skanowania.");
        await SaveResultAsync(result, cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<RelayShieldScanResult>> GetHistoryAsync(
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 1000);
        _paths.EnsureDirectories();
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureTableAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, TargetPath, TargetName, Status, ExitCode, Output, Sha256, Size,
                   AntivirusSignatureVersion, DetectedThreatsJson, WasQuarantined, ThreatCount,
                   Severity, DefenderAction, Reason, ScannedAt, GameId, ModId
            FROM RelayShieldScans
            ORDER BY ScannedAt DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var results = new List<RelayShieldScanResult>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var threatsJson = reader.IsDBNull(9) ? "[]" : reader.GetString(9);
            IReadOnlyList<string> threats;
            try
            {
                threats = JsonSerializer.Deserialize<List<string>>(threatsJson) ?? [];
            }
            catch (JsonException)
            {
                threats = [];
            }

            results.Add(new RelayShieldScanResult
            {
                Id = Guid.Parse(reader.GetString(0)),
                GameId = reader.IsDBNull(16) ? null : Guid.Parse(reader.GetString(16)),
                ModId = reader.IsDBNull(17) ? null : Guid.Parse(reader.GetString(17)),
                TargetPath = reader.GetString(1),
                TargetName = reader.GetString(2),
                Status = reader.GetString(3),
                ExitCode = reader.GetInt32(4),
                Output = reader.GetString(5),
                Sha256 = reader.GetString(6),
                Size = reader.GetInt64(7),
                AntivirusSignatureVersion = reader.IsDBNull(8) ? null : reader.GetString(8),
                DetectedThreats = threats,
                WasQuarantined = reader.GetInt64(10) != 0,
                ThreatCount = reader.IsDBNull(11) ? ParseThreatCount(reader.GetString(5), threats.Count) : reader.GetInt32(11),
                Severity = reader.IsDBNull(12) ? ParseSeverity(reader.GetString(5)) : reader.GetString(12),
                DefenderAction = reader.IsDBNull(13)
                    ? ParseDefenderAction(reader.GetString(5), reader.GetInt64(10) != 0)
                    : reader.GetString(13),
                Reason = reader.IsDBNull(14) ? ParseReason(reader.GetString(5)) : reader.GetString(14),
                ScannedAt = DateTimeOffset.Parse(reader.GetString(15))
            });
        }
        return results;
    }

    private async Task SaveResultAsync(
        RelayShieldScanResult result,
        CancellationToken cancellationToken)
    {
        _paths.EnsureDirectories();
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureTableAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO RelayShieldScans
                (Id, TargetPath, TargetName, Status, ExitCode, Output, Sha256, Size,
                 AntivirusSignatureVersion, DetectedThreatsJson, WasQuarantined, ThreatCount,
                 Severity, DefenderAction, Reason, ScannedAt, GameId, ModId)
            VALUES
                ($id, $targetPath, $targetName, $status, $exitCode, $output, $sha256, $size,
                 $signatureVersion, $threatsJson, $wasQuarantined, $threatCount,
                 $severity, $defenderAction, $reason, $scannedAt, $gameId, $modId);
            """;
        command.Parameters.AddWithValue("$id", result.Id.ToString("D"));
        command.Parameters.AddWithValue("$targetPath", result.TargetPath);
        command.Parameters.AddWithValue("$targetName", result.TargetName);
        command.Parameters.AddWithValue("$status", result.Status);
        command.Parameters.AddWithValue("$exitCode", result.ExitCode);
        command.Parameters.AddWithValue("$output", result.Output);
        command.Parameters.AddWithValue("$sha256", result.Sha256);
        command.Parameters.AddWithValue("$size", result.Size);
        command.Parameters.AddWithValue("$signatureVersion",
            (object?)result.AntivirusSignatureVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$threatsJson",
            JsonSerializer.Serialize(result.DetectedThreats));
        command.Parameters.AddWithValue("$wasQuarantined", result.WasQuarantined ? 1 : 0);
        command.Parameters.AddWithValue("$threatCount", result.ThreatCount);
        command.Parameters.AddWithValue("$severity", result.Severity);
        command.Parameters.AddWithValue("$defenderAction", result.DefenderAction);
        command.Parameters.AddWithValue("$reason", result.Reason);
        command.Parameters.AddWithValue("$scannedAt", result.ScannedAt.ToString("O"));
        command.Parameters.AddWithValue("$gameId", (object?)result.GameId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$modId", (object?)result.ModId?.ToString("D") ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        _paths.EnsureDirectories();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.ShieldDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        };
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(builder.ToString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task EnsureTableAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS RelayShieldScans (
                Id TEXT NOT NULL PRIMARY KEY,
                TargetPath TEXT NOT NULL,
                TargetName TEXT NOT NULL,
                Status TEXT NOT NULL,
                ExitCode INTEGER NOT NULL,
                Output TEXT NOT NULL,
                Sha256 TEXT NOT NULL,
                Size INTEGER NOT NULL,
                AntivirusSignatureVersion TEXT NULL,
                DetectedThreatsJson TEXT NOT NULL,
                WasQuarantined INTEGER NOT NULL,
                ThreatCount INTEGER NOT NULL DEFAULT 0,
                Severity TEXT NOT NULL DEFAULT 'Nie podano przez Defendera',
                DefenderAction TEXT NOT NULL DEFAULT 'Nie podano w komunikacie Defendera',
                Reason TEXT NOT NULL DEFAULT 'Nie podano w komunikacie Defendera',
                ScannedAt TEXT NOT NULL,
                GameId TEXT NULL,
                ModId TEXT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        await using var columnsCommand = connection.CreateCommand();
        columnsCommand.CommandText = "PRAGMA table_info(RelayShieldScans);";
        await using var reader = await columnsCommand.ExecuteReaderAsync(cancellationToken);
        var hasThreatCount = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (string.Equals(reader.GetString(1), "ThreatCount", StringComparison.OrdinalIgnoreCase))
            {
                hasThreatCount = true;
                break;
            }
        }
        await reader.DisposeAsync();
        if (!hasThreatCount)
        {
            await using var alterCommand = connection.CreateCommand();
            alterCommand.CommandText =
                "ALTER TABLE RelayShieldScans ADD COLUMN ThreatCount INTEGER NOT NULL DEFAULT 0;";
            await alterCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var (column, definition) in new (string, string)[]
        {
            ("Severity", "TEXT NOT NULL DEFAULT 'Nie podano przez Defendera'"),
            ("DefenderAction", "TEXT NOT NULL DEFAULT 'Nie podano w komunikacie Defendera'"),
            ("Reason", "TEXT NOT NULL DEFAULT 'Nie podano w komunikacie Defendera'"),
            ("GameId", "TEXT NULL"),
            ("ModId", "TEXT NULL")
        })
        {
            await using var reportColumnsCommand = connection.CreateCommand();
            reportColumnsCommand.CommandText = "PRAGMA table_info(RelayShieldScans);";
            await using var reportReader =
                await reportColumnsCommand.ExecuteReaderAsync(cancellationToken);
            var hasColumn = false;
            while (await reportReader.ReadAsync(cancellationToken))
            {
                if (string.Equals(
                        reportReader.GetString(1),
                        column,
                        StringComparison.OrdinalIgnoreCase))
                {
                    hasColumn = true;
                    break;
                }
            }
            await reportReader.DisposeAsync();

            if (!hasColumn)
            {
                await using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText =
                    $"ALTER TABLE RelayShieldScans ADD COLUMN {column} {definition};";
                await alterCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static string? FindMpCmdRun()
    {
        var candidates = new List<string>();
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var platformRoot = Path.Combine(programFiles, "Windows Defender", "Platform");
        candidates.AddRange(EnumerateDefenderPlatformCandidates(platformRoot));

        var defaultPath = Path.Combine(programFiles, "Windows Defender", "MpCmdRun.exe");
        if (File.Exists(defaultPath))
            candidates.Add(defaultPath);

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var programDataPlatformRoot = Path.Combine(
            programData,
            "Microsoft",
            "Windows Defender",
            "Platform");
        candidates.AddRange(EnumerateDefenderPlatformCandidates(programDataPlatformRoot));

        return candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists)
            .Select(path => new
            {
                Path = path,
                Version = TryGetFileVersion(path)
            })
            .OrderByDescending(item => item.Version)
            .Select(item => item.Path)
            .FirstOrDefault();
    }

    internal static IEnumerable<string> EnumerateDefenderPlatformCandidates(string platformRoot)
    {
        if (!Directory.Exists(platformRoot))
            yield break;

        foreach (var candidate in Directory.EnumerateFiles(platformRoot, "MpCmdRun.exe"))
            yield return candidate;

        foreach (var directory in Directory.EnumerateDirectories(platformRoot))
        {
            var name = Path.GetFileName(directory);
            if (!string.Equals(name, "CurrentVersion", StringComparison.OrdinalIgnoreCase)
                && !Version.TryParse(name.Split('-', 2)[0], out _))
                continue;

            var candidate = Path.Combine(directory, "MpCmdRun.exe");
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(candidate);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            if ((attributes & FileAttributes.Directory) == 0)
                yield return candidate;
        }
    }

    private static Version TryGetFileVersion(string path)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(path).FileVersion is { } version
                ? Version.Parse(version)
                : new Version(0, 0);
        }
        catch
        {
            return new Version(0, 0);
        }
    }

    private static string? FindWindowsPowerShell()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            "powershell.exe"
        };
        foreach (var candidate in candidates)
        {
            if (candidate != "powershell.exe" && File.Exists(candidate))
                return candidate;
            if (candidate == "powershell.exe")
                return candidate;
        }
        return null;
    }

    private async Task<ProcessResult> RunProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception exception)
        {
            return new ProcessResult(
                -1,
                string.Empty,
                $"{exception.GetType().Name}: {exception.Message}");
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(true);
            }
            catch (InvalidOperationException)
            {
            }
            catch (Win32Exception exception)
            {
                await LogProcessTerminationFailureAsync(exception);
            }
            catch (NotSupportedException exception)
            {
                await LogProcessTerminationFailureAsync(exception);
            }
            throw;
        }

        return new ProcessResult(
            process.ExitCode,
            await outputTask,
            await errorTask);
    }

    private async Task LogProcessTerminationFailureAsync(Exception exception)
    {
        var message = $"Could not stop the Microsoft Defender scan process after cancellation: {exception.Message}";
        if (_logger is null)
        {
            Trace.TraceError(message);
            return;
        }

        await _logger.WriteAsync("WARN", message, CancellationToken.None);
    }

    private static string ParseScanStatus(int exitCode, string output)
    {
        if (Contains(output, "access denied", "permission denied", "odmowa dostępu", "nie masz uprawnień"))
            return "PERMISSION_DENIED";
        if (Contains(output, "interrupted", "cancelled", "canceled", "przerwane", "anulowane"))
            return "INTERRUPTED";
        if (ParseWasQuarantined(output))
            return "QUARANTINE";
        if (ParseThreatCount(output, 0) > 0)
            return "THREAT_FOUND";
        if (exitCode == 0 &&
            Contains(output,
                "no threats found",
                "no threats detected",
                "found no threats",
                "found 0 threats",
                "no malware",
                "no detections found",
                "no detection found",
                "no threat detected",
                "nie znaleziono zagrożeń"))
            return "CLEAN";
        if (Contains(output,
                "threats found",
                "threat found",
                "threat detected",
                "detected threat",
                "zgłoszono zagrożenie",
                "znaleziono zagrożenie"))
            return "THREAT_FOUND";
        if (exitCode == 0)
            return "INCONCLUSIVE";
        return "ERROR";
    }

    private static bool ParseWasQuarantined(string output)
    {
        return Contains(output,
            "has been quarantined",
            "was quarantined",
            "actiontaken: quarantined",
            "moved to quarantine",
            "actiontaken: quarantine",
            "action: quarantine",
            "action: quarantined",
            "quarantined successfully",
            "przeniesiono do kwarantanny",
            "został poddany kwarantannie",
            "zostało poddane kwarantannie",
            "poddano kwarantannie");
    }

    private static DateTimeOffset? ParseDetectionTime(string value)
    {
        if (DateTimeOffset.TryParse(value, out var parsed))
            return parsed;

        var match = Regex.Match(
            value,
            @"^/Date\((?<milliseconds>-?\d+)(?:[+-]\d{4})?\)/$",
            RegexOptions.CultureInvariant);
        if (!match.Success
            || !long.TryParse(match.Groups["milliseconds"].Value, out var milliseconds))
            return null;

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static int ParseThreatCount(string output, int detectedNamesCount)
    {
        var match = Regex.Match(
            output,
            @"\bfound\s+(?<count>\d+)\s+threats?\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success
            && int.TryParse(match.Groups["count"].Value, out var count))
        {
            return count;
        }
        return detectedNamesCount;
    }

    private static IReadOnlyList<string> ParseThreats(string output)
    {
        var threats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in output.Split(
                     ['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            var lower = trimmed.ToLowerInvariant();
            string? threat = null;

            if (lower.StartsWith("threat name")
                || lower.StartsWith("threat:")
                || lower.StartsWith("nazwa zagrożenia")
                || lower.StartsWith("wykryte zagrożenie"))
            {
                var separator = trimmed.IndexOf(':');
                threat = separator >= 0 && separator + 1 < trimmed.Length
                    ? trimmed[(separator + 1)..].Trim()
                    : trimmed;
            }
            else if (lower.Contains("threat name")
                     || lower.Contains("nazwa zagrożenia")
                     || lower.Contains("wykryto zagrożenie"))
            {
                threat = trimmed;
            }

            if (!string.IsNullOrWhiteSpace(threat))
                threats.Add(threat);
        }
        return threats.ToArray();
    }

    private static string ParseSeverity(string output)
    {
        var lower = output.ToLowerInvariant();
        if (Contains(lower, "severity: severe", "severity severe", "poziom: poważne", "poważne zagrożenie"))
            return "POWAŻNE";
        if (Contains(lower, "severity: high", "severity high", "poziom: wysokie", "wysokie zagrożenie"))
            return "WYSOKIE";
        if (Contains(lower, "severity: medium", "severity medium", "poziom: średnie", "srednie zagrożenie"))
            return "ŚREDNIE";
        if (Contains(lower, "severity: low", "severity low", "poziom: niskie", "niskie zagrożenie"))
            return "NISKIE";
        return "Nie podano przez Defendera";
    }

    private static string ParseDefenderAction(string output, bool wasQuarantined)
    {
        var actions = new List<string>();
        if (wasQuarantined)
            actions.Add("Podjęto kwarantannę");
        if (Contains(output, "cleaning started", "czyszczenie rozpoczęte"))
            actions.Add("Rozpoczęto oczyszczanie");
        if (Contains(output, "cleaning finished", "czyszczenie zakończone"))
            actions.Add("Zakończono oczyszczanie");
        if (Contains(output, "was removed", "has been removed", "zostało usunięte", "został usunięty"))
            actions.Add("Usunięto element");
        if (Contains(output, "was blocked", "has been blocked", "zablokowano"))
            actions.Add("Zablokowano element");

        return actions.Count > 0
            ? string.Join("; ", actions)
            : "Nie podano w komunikacie Defendera";
    }

    private static string ParseReason(string output)
    {
        foreach (var line in output.Split(
                     ['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            var lower = trimmed.ToLowerInvariant();
            if (Contains(lower, "reason:", "powód:", "przyczyna:", "cause:"))
                return trimmed;
        }
        return "Nie podano w komunikacie Defendera";
    }

    internal static async Task<string> CalculateTargetHashAsync(
        string path,
        CancellationToken cancellationToken,
        IDictionary<string, string>? fileHashes = null)
    {
        path = Path.GetFullPath(path);
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) is { } parent)
            ModLibraryService.EnsureNoReparsePoints(parent, path);

        if (File.Exists(path))
        {
            await using var stream = File.OpenRead(path);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        if (Directory.Exists(path))
        {
            var root = Path.GetFullPath(path);
            using var aggregate = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in EnumerateScanFiles(root, cancellationToken)
                         .OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ModLibraryService.EnsureNoReparsePoints(root, file);
                var relative = Path.GetRelativePath(root, file);
                var relativeBytes = Encoding.UTF8.GetBytes(relative.Replace('\\', '/'));
                var nameLength = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32BigEndian(nameLength, relativeBytes.Length);
                aggregate.AppendData(nameLength);
                aggregate.AppendData(relativeBytes);
                await using var stream = File.OpenRead(file);
                var hash = await SHA256.HashDataAsync(stream, cancellationToken);
                aggregate.AppendData(hash);
                fileHashes?.Add(file, Convert.ToHexString(hash));
            }
            return Convert.ToHexString(aggregate.GetHashAndReset()).ToLowerInvariant();
        }

        return string.Empty;
    }

    internal static IEnumerable<string> EnumerateScanFiles(string root, CancellationToken cancellationToken)
    {
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Ścieżka skanowania zawiera punkt ponownej analizy: {entry}");
                if ((attributes & FileAttributes.Directory) != 0)
                    directories.Push(entry);
                else
                    yield return entry;
            }
        }
    }

    internal static async Task<bool> HasUnchangedScanTargetAsync(
        string path, string expectedHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedHash))
            return false;
        try
        {
            var actualHash = await CalculateTargetHashAsync(path, cancellationToken);
            return actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long CalculateTargetSize(string path)
    {
        if (File.Exists(path))
            return new FileInfo(path).Length;
        if (!Directory.Exists(path))
            return 0;
        return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
            .Sum(file => new FileInfo(file).Length);
    }

    private static bool Contains(string value, params string[] terms)
    {
        return terms.Any(term =>
            value.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeError(string output)
    {
        var line = output.Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(value => value.Contains("error", StringComparison.OrdinalIgnoreCase)
                                     || value.Contains("cannot", StringComparison.OrdinalIgnoreCase)
                                     || value.Contains("nie można", StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(line)
            ? "Nie udało się odczytać stanu Microsoft Defender."
            : line.Trim();
    }

    private static bool ReadJsonBoolean(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetInt32(out var number) && number != 0,
            _ => false
        };
    }

    private static string ReadJsonString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            _ => value.ToString()
        };
    }

    private static RelayShieldScanResult CreatePreReadThreatResult(
        string path,
        ThreatDetectionHistory detection,
        Guid? gameId,
        Guid? modId) =>
        new()
        {
            GameId = gameId,
            ModId = modId,
            TargetPath = Path.GetFullPath(path),
            TargetName = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)),
            Status = "THREAT_FOUND",
            ExitCode = -2147024891,
            Output = detection.Output,
            Sha256 = string.Empty,
            Size = 0,
            DetectedThreats = detection.ThreatNames.Count > 0
                ? detection.ThreatNames
                : ["Nie podano nazwy zagrożenia przez system Windows"],
            WasQuarantined = detection.WasQuarantined || ParseWasQuarantined(detection.Output),
            ThreatCount = detection.Count,
            DefenderAction = detection.ActionSuccess
                ? "Microsoft Defender potwierdził wykonanie działania"
                : "Microsoft Defender wykrył zagrożenie przed odczytem",
            Reason = "Microsoft Defender zgłosił zagrożenie dla pliku przed odczytem.",
            ScannedAt = DateTimeOffset.UtcNow
        };

    private static async Task<bool> DetectKnownEicarSignatureAsync(
        string path,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            const string eicarMarker =
                "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

            if (File.Exists(path))
            {
                if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var archive = ZipFile.OpenRead(path);
                        foreach (var entry in archive.Entries.Where(item =>
                            !item.FullName.EndsWith("/", StringComparison.Ordinal)
                            && !item.FullName.EndsWith("\\", StringComparison.Ordinal)))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (entry.Length > 1024 * 1024)
                                continue;
                            using var stream = entry.Open();
                            using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096);
                            var content = reader.ReadToEnd();
                            if (content.Contains(eicarMarker, StringComparison.Ordinal))
                                return true;
                        }
                    }
                    catch (InvalidDataException) { }
                }

                if (new FileInfo(path).Length <= 1024 * 1024)
                {
                    var content = File.ReadAllText(path, Encoding.ASCII);
                    if (content.Contains(eicarMarker, StringComparison.Ordinal))
                        return true;
                }
            }

            if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (new FileInfo(file).Length > 1024 * 1024)
                        continue;
                    var content = File.ReadAllText(file, Encoding.ASCII);
                    if (content.Contains(eicarMarker, StringComparison.Ordinal))
                        return true;
                }
            }

            return false;
        }, cancellationToken);
    }

    public void ReportProgress(int percent, string phase, string description)
    {
        ProgressChanged?.Invoke(
            this,
            new RelayShieldProgress(percent, phase, description));
    }

    private sealed record ThreatDetectionHistory(
        int Count,
        IReadOnlyList<string> ThreatNames,
        string Output,
        bool ActionSuccess,
        bool WasQuarantined);

    private async Task<ThreatDetectionHistory> GetRecentThreatDetectionsAsync(
        string targetPath,
        CancellationToken cancellationToken)
    {
        var powershell = FindWindowsPowerShell();
        if (powershell is null)
            return new ThreatDetectionHistory(0, [], string.Empty, false, false);

        try
        {
            var script =
                "$names = @{}; Get-MpThreat -ErrorAction SilentlyContinue | ForEach-Object { $names[[string]$_.ThreatID] = $_.ThreatName }; Get-MpThreatDetection -ErrorAction SilentlyContinue | Sort-Object InitialDetectionTime -Descending | Select-Object -First 100 ThreatID,@{Name='ThreatName';Expression={$names[[string]$_.ThreatID]}},ActionSuccess,ActionTaken,CleaningActionID,ThreatStatusID,InitialDetectionTime,Resources | ConvertTo-Json -Compress -Depth 5";
            using var historyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                historyTimeout.Token);
            var processResult = await RunProcessAsync(
                powershell,
                ["-NoProfile", "-NonInteractive", "-Command", script],
                linkedCancellation.Token);
            if (string.IsNullOrWhiteSpace(processResult.Output))
                return new ThreatDetectionHistory(0, [], string.Empty, false, false);

            using var document = JsonDocument.Parse(processResult.Output);
            var root = document.RootElement;
            var entries = root.ValueKind == JsonValueKind.Array
                ? root.EnumerateArray().ToArray()
                : [root];

            var targetFullPath = Path.GetFullPath(targetPath);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lines = new List<string>();
            var count = 0;
            var actionSuccess = false;
            var wasQuarantined = false;

            foreach (var entry in entries)
            {
                var threatName = ReadJsonString(entry, "ThreatName");
                var resources = entry.TryGetProperty("Resources", out var resourceElement)
                    ? ReadJsonResources(resourceElement)
                    : [];
                var matchesTarget = resources.Any(resource =>
                    ResourceMatchesTarget(resource, targetFullPath));
                if (!matchesTarget)
                    continue;

                var detectedAt = ParseDetectionTime(ReadJsonString(entry, "InitialDetectionTime"));
                if (detectedAt.HasValue
                    && (DateTimeOffset.UtcNow - detectedAt.Value.ToUniversalTime() > TimeSpan.FromMinutes(10)
                        || detectedAt.Value.ToUniversalTime() - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(1)))
                    continue;

                count++;
                if (!string.IsNullOrWhiteSpace(threatName))
                    names.Add(threatName);
                var actionTaken = ReadDetectionAction(entry);
                actionSuccess |= ReadJsonBoolean(entry, "ActionSuccess");
                wasQuarantined |= IsQuarantinedDetection(entry);
                lines.Add(string.IsNullOrWhiteSpace(actionTaken)
                    ? $"Threat detection: {threatName}"
                    : $"Threat detection: {threatName}; ActionTaken: {actionTaken}");
                foreach (var resource in resources)
                    lines.Add($"Resource: {resource}");
            }

            return new ThreatDetectionHistory(
                count,
                names.ToArray(),
                string.Join(Environment.NewLine, lines),
                actionSuccess,
                wasQuarantined);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ThreatDetectionHistory(0, [], string.Empty, false, false);
        }
        catch (JsonException)
        {
            return new ThreatDetectionHistory(0, [], string.Empty, false, false);
        }
        catch (InvalidOperationException)
        {
            return new ThreatDetectionHistory(0, [], string.Empty, false, false);
        }
    }

    private async Task<ThreatDetectionHistory> GetRecentThreatDetectionsWithRetryAsync(
        string targetPath,
        CancellationToken cancellationToken)
    {
        var detection = new ThreatDetectionHistory(0, [], string.Empty, false, false);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            detection = await GetRecentThreatDetectionsAsync(targetPath, cancellationToken);
            if (detection.Count > 0)
                break;
            if (attempt < 2)
                await Task.Delay(400, cancellationToken);
        }
        return detection;
    }

    private static string ReadDetectionAction(JsonElement entry)
    {
        var action = ReadJsonString(entry, "ActionTaken");
        if (!string.IsNullOrWhiteSpace(action))
            return action;

        return ReadDetectionInteger(entry, "ThreatStatusID") switch
        {
            2 => "Cleaned",
            3 => "Quarantined",
            4 => "Removed",
            5 => "Allowed",
            6 => "Blocked",
            102 => "Quarantine failed",
            103 => "Removal failed",
            _ => string.Empty
        };
    }

    private static bool IsQuarantinedDetection(JsonElement entry) =>
        ReadDetectionInteger(entry, "ThreatStatusID") == 3
        || ReadDetectionInteger(entry, "CleaningActionID") == 2;

    private static int ReadDetectionInteger(JsonElement entry, string name)
    {
        if (!entry.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        return int.TryParse(value.ToString(), out number) ? number : 0;
    }

    private static bool ResourceMatchesTarget(string resource, string targetFullPath)
    {
        var normalizedResource = resource.Replace('/', '\\');
        var normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetFullPath))
            .Replace('/', '\\');
        var searchFrom = 0;
        while (searchFrom < normalizedResource.Length)
        {
            var index = normalizedResource.IndexOf(
                normalizedTarget,
                searchFrom,
                StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                return false;

            var end = index + normalizedTarget.Length;
            if (end == normalizedResource.Length
                || normalizedResource[end] is '\\' or '/' or '!' or '|' or '>')
                return true;
            if (normalizedResource[end] == '-'
                && end + 1 < normalizedResource.Length
                && normalizedResource[end + 1] == '>')
                return true;

            searchFrom = index + 1;
        }
        return false;
    }

    private static IReadOnlyList<string> ReadJsonResources(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            return element.EnumerateArray()
                .Select(ReadJsonResource)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .ToArray();
        return [ReadJsonResource(element)];
    }

    private static string ReadJsonResource(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            _ => element.ToString()
        };
    }

    private sealed record ProcessResult(
        int ExitCode,
        string StandardOutput,
        string StandardError)
    {
        public string Output =>
            string.Join(Environment.NewLine,
                new[] { StandardOutput, StandardError }.Where(value =>
                    !string.IsNullOrWhiteSpace(value)));
    }
}
