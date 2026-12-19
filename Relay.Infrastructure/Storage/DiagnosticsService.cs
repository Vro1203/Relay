using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Logging;

namespace Relay.Infrastructure.Storage;

public sealed partial class DiagnosticsService(
    IAppDataPaths paths) : IDiagnosticsService
{
    private const int MaxLogBytesPerFile = 512 * 1024;
    private const int MaxLogFilesPerGame = 12;
    private const int MaxEventsPerScan = 50;
    private const int MaxTechnicalLineLength = 4096;
    private static readonly TimeSpan MaximumLogAge = TimeSpan.FromDays(30);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> ScanGates = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<DiagnosticEvent> RecordEventAsync(
        DiagnosticEvent diagnostic,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var normalized = Sanitize(diagnostic) with
        {
            ApplicationVersion = RelayApplicationInfo.Version,
            BuildConfiguration = RelayApplicationInfo.BuildConfiguration
        };
        var signature = CreateSignature(normalized);
        var id = Convert.ToHexString(Convert.FromHexString(signature)[..16]).ToLowerInvariant();
        normalized = normalized with
        {
            Id = id,
            FirstSeenAt = diagnostic.FirstSeenAt == default ? DateTimeOffset.UtcNow : diagnostic.FirstSeenAt,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var payload = JsonSerializer.Serialize(normalized, JsonOptions);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiagnosticsEvents (Id, Signature, GameId, PayloadJson, IsActive, IsRead, FirstSeenAt, UpdatedAt)
            VALUES ($id, $signature, $gameId, $payload, 1, $isRead, $firstSeenAt, $updatedAt)
            ON CONFLICT(Signature) DO UPDATE SET
                PayloadJson = excluded.PayloadJson,
                IsActive = 1,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$id", normalized.Id);
        command.Parameters.AddWithValue("$signature", signature);
        command.Parameters.AddWithValue("$gameId", normalized.GameId?.ToString("D") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$isRead", normalized.IsRead ? 1 : 0);
        command.Parameters.AddWithValue("$firstSeenAt", normalized.FirstSeenAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", normalized.UpdatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return normalized;
    }

    public async Task<IReadOnlyList<DiagnosticEvent>> GetActiveEventsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT PayloadJson, IsRead FROM DiagnosticsEvents
            WHERE IsActive = 1 ORDER BY UpdatedAt DESC;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var events = new List<DiagnosticEvent>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var diagnostic = JsonSerializer.Deserialize<DiagnosticEvent>(reader.GetString(0), JsonOptions);
            if (diagnostic is not null)
                events.Add(diagnostic with { IsRead = reader.GetInt32(1) != 0 });
        }
        return events;
    }

    public async Task<bool> AcknowledgeAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiagnosticsEvents SET IsRead = 1 WHERE Id = $id AND IsActive = 1;";
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> ResolveAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DiagnosticsEvents
            SET IsActive = 0, IsRead = 1, UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<DiagnosticsLogScanResult> AnalyzeGameLogsAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks = null,
        ModConflictCheckRecord? conflicts = null,
        ModLoadOrderRecord? loadOrder = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mods);
        var gate = ScanGates.GetOrAdd(game.Id, _ => new SemaphoreSlim(1, 1));
        var wait = Stopwatch.StartNew();
        await gate.WaitAsync(cancellationToken);
        wait.Stop();
        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        long bytesRead = 0;
        var repeatedAnalyses = 0;
        var filesScanned = 0;
        var events = new List<DiagnosticEvent>();
        var seenEventIds = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var logPath in GetLogPaths(game)
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .Where(File.Exists)
                         .Take(MaxLogFilesPerGame))
            {
                if (events.Count >= MaxEventsPerScan)
                    break;
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(logPath))
                    continue;

                var fileInfo = new FileInfo(logPath);
                if (fileInfo.Length <= 0
                    || DateTime.UtcNow - fileInfo.LastWriteTimeUtc > MaximumLogAge)
                {
                    continue;
                }

                var cursor = await GetCursorAsync(game.Id, logPath, cancellationToken);
                var offset = GetReadOffset(cursor, fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks);
                var readLength = Math.Min(fileInfo.Length - offset, MaxLogBytesPerFile);
                if (readLength <= 0)
                    continue;

                var content = await ReadBytesAsync(logPath, offset, (int)readLength, cancellationToken);
                bytesRead += content.Length;
                filesScanned++;
                var lineStart = 0;
                if (offset > 0)
                {
                    var previousByte = await ReadBytesAsync(logPath, offset - 1, 1, cancellationToken);
                    if (previousByte.Length == 0 || previousByte[0] != (byte)'\n')
                    {
                        var firstNewline = Array.IndexOf(content, (byte)'\n');
                        if (firstNewline < 0)
                        {
                            await SaveCursorAsync(
                                game.Id,
                                logPath,
                                offset + content.Length,
                                fileInfo.Length,
                                fileInfo.LastWriteTimeUtc.Ticks,
                                cancellationToken);
                            continue;
                        }
                        lineStart = firstNewline + 1;
                    }
                }
                else if (Array.IndexOf(content, (byte)'\n') < 0
                    && content.Length > MaxTechnicalLineLength)
                {
                    await SaveCursorAsync(
                        game.Id,
                        logPath,
                        offset + content.Length,
                        fileInfo.Length,
                        fileInfo.LastWriteTimeUtc.Ticks,
                        cancellationToken);
                    continue;
                }

                var lineNumber = 0;
                async Task AnalyzeLineAsync(string line, int currentLineNumber)
                {
                    if (!IsDiagnosticLine(line))
                        return;

                    var analysis = AnalyzeLine(
                        game, mods, logPath, currentLineNumber, line, dependencyChecks, conflicts, loadOrder);
                    var saved = await RecordEventAsync(analysis, cancellationToken);
                    if (seenEventIds.Add(saved.Id))
                        events.Add(saved);
                    else
                        repeatedAnalyses++;
                }

                var consumedBytes = lineStart;
                var reachedEventLimit = false;
                for (var index = lineStart; index < content.Length; index++)
                {
                    if (content[index] != (byte)'\n')
                        continue;

                    lineNumber++;
                    await AnalyzeLineAsync(
                        Encoding.UTF8.GetString(content, lineStart, index - lineStart),
                        lineNumber);
                    lineStart = index + 1;
                    consumedBytes = lineStart;
                    if (events.Count >= MaxEventsPerScan)
                    {
                        reachedEventLimit = true;
                        break;
                    }
                }

                if (!reachedEventLimit && lineStart < content.Length)
                {
                    lineNumber++;
                    await AnalyzeLineAsync(
                        Encoding.UTF8.GetString(content, lineStart, content.Length - lineStart),
                        lineNumber);
                }

                await SaveCursorAsync(
                    game.Id,
                    logPath,
                    offset + consumedBytes,
                    fileInfo.Length,
                    fileInfo.LastWriteTimeUtc.Ticks,
                    cancellationToken);
            }
        }
        finally
        {
            timer.Stop();
            var cpuAfter = process.TotalProcessorTime;
            try
            {
                await RecordPerformanceAsync(new DiagnosticsPerformanceSample
                {
                    Operation = "GameLogDiagnostics",
                    Stage = "ReadAndAnalyze",
                    GameId = game.Id,
                    GameName = game.Name,
                    StartedAt = started,
                    DurationMilliseconds = timer.Elapsed.TotalMilliseconds,
                    LockWaitMilliseconds = wait.Elapsed.TotalMilliseconds,
                    RepeatedAnalysisCount = repeatedAnalyses,
                    DiskBytesRead = bytesRead,
                    ProcessCpuMilliseconds = Math.Max(0, (long)(cpuAfter - cpuBefore).TotalMilliseconds),
                    WorkingSetBytes = process.WorkingSet64
                }, CancellationToken.None);
            }
            finally
            {
                gate.Release();
            }
        }

        return new DiagnosticsLogScanResult
        {
            Events = events,
            FilesScanned = filesScanned,
            BytesRead = bytesRead
        };
    }

    public async Task RecordPerformanceAsync(
        DiagnosticsPerformanceSample sample,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sample);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiagnosticsPerformanceSamples (
                Operation, Stage, GameId, GameName, StartedAt, DurationMilliseconds,
                LockWaitMilliseconds, ApiRequestCount, RepeatedAnalysisCount,
                DiskBytesRead, DiskBytesWritten, ProcessCpuMilliseconds, WorkingSetBytes)
            VALUES (
                $operation, $stage, $gameId, $gameName, $startedAt, $duration,
                $lockWait, $apiRequests, $repeatedAnalyses,
                $diskRead, $diskWritten, $cpu, $workingSet);
            DELETE FROM DiagnosticsPerformanceSamples
            WHERE Id NOT IN (
                SELECT Id FROM DiagnosticsPerformanceSamples ORDER BY Id DESC LIMIT 20000);
            """;
        command.Parameters.AddWithValue("$operation", sample.Operation);
        command.Parameters.AddWithValue("$stage", sample.Stage ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$gameId", sample.GameId?.ToString("D") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$gameName", sample.GameName ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$startedAt", sample.StartedAt.ToString("O"));
        command.Parameters.AddWithValue("$duration", Math.Max(0, sample.DurationMilliseconds));
        command.Parameters.AddWithValue("$lockWait", sample.LockWaitMilliseconds is { } lockWait
            ? Math.Max(0, lockWait) : DBNull.Value);
        command.Parameters.AddWithValue("$apiRequests", sample.ApiRequestCount is { } apiRequests
            ? Math.Max(0, apiRequests) : DBNull.Value);
        command.Parameters.AddWithValue("$repeatedAnalyses", sample.RepeatedAnalysisCount is { } repeated
            ? Math.Max(0, repeated) : DBNull.Value);
        command.Parameters.AddWithValue("$diskRead", sample.DiskBytesRead is { } diskRead
            ? Math.Max(0, diskRead) : DBNull.Value);
        command.Parameters.AddWithValue("$diskWritten", sample.DiskBytesWritten is { } diskWritten
            ? Math.Max(0, diskWritten) : DBNull.Value);
        command.Parameters.AddWithValue("$cpu", sample.ProcessCpuMilliseconds is { } cpu
            ? Math.Max(0, cpu) : DBNull.Value);
        command.Parameters.AddWithValue("$workingSet", sample.WorkingSetBytes is { } workingSet
            ? Math.Max(0, workingSet) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DiagnosticsPerformanceSample>> GetRecentPerformanceAsync(
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 20000)
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be between 1 and 20000.");

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Operation, Stage, GameId, GameName, StartedAt, DurationMilliseconds,
                LockWaitMilliseconds, ApiRequestCount, RepeatedAnalysisCount,
                DiskBytesRead, DiskBytesWritten, ProcessCpuMilliseconds, WorkingSetBytes
            FROM DiagnosticsPerformanceSamples ORDER BY Id DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var samples = new List<DiagnosticsPerformanceSample>();
        while (await reader.ReadAsync(cancellationToken))
        {
            samples.Add(new DiagnosticsPerformanceSample
            {
                Operation = reader.GetString(0),
                Stage = reader.IsDBNull(1) ? null : reader.GetString(1),
                GameId = reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)),
                GameName = reader.IsDBNull(3) ? null : reader.GetString(3),
                StartedAt = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                DurationMilliseconds = reader.GetDouble(5),
                LockWaitMilliseconds = reader.IsDBNull(6) ? null : reader.GetDouble(6),
                ApiRequestCount = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                RepeatedAnalysisCount = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                DiskBytesRead = reader.IsDBNull(9) ? null : reader.GetInt64(9),
                DiskBytesWritten = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                ProcessCpuMilliseconds = reader.IsDBNull(11) ? null : reader.GetInt64(11),
                WorkingSetBytes = reader.IsDBNull(12) ? null : reader.GetInt64(12)
            });
        }
        return samples;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 5
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private async Task<(long Offset, long Length, long LastWriteTicks)?> GetCursorAsync(
        Guid gameId,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ByteOffset, FileLength, LastWriteTimeUtcTicks
            FROM DiagnosticsLogCursors WHERE GameId = $gameId AND SourcePath = $path;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$path", Path.GetFullPath(sourcePath));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
            : null;
    }

    private static long GetReadOffset(
        (long Offset, long Length, long LastWriteTicks)? cursor,
        long currentLength,
        long currentWriteTicks)
    {
        if (cursor is null)
            return Math.Max(0, currentLength - MaxLogBytesPerFile);
        var saved = cursor.Value;
        if (currentLength < saved.Offset)
            return 0;
        if (currentLength == saved.Length && currentWriteTicks != saved.LastWriteTicks)
            return Math.Max(0, currentLength - MaxLogBytesPerFile);
        return Math.Max(saved.Offset, currentLength - MaxLogBytesPerFile);
    }

    private async Task SaveCursorAsync(
        Guid gameId,
        string sourcePath,
        long offset,
        long length,
        long lastWriteTicks,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiagnosticsLogCursors (GameId, SourcePath, ByteOffset, FileLength, LastWriteTimeUtcTicks)
            VALUES ($gameId, $path, $offset, $length, $lastWrite)
            ON CONFLICT(GameId, SourcePath) DO UPDATE SET
                ByteOffset = excluded.ByteOffset,
                FileLength = excluded.FileLength,
                LastWriteTimeUtcTicks = excluded.LastWriteTimeUtcTicks;
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$path", Path.GetFullPath(sourcePath));
        command.Parameters.AddWithValue("$offset", offset);
        command.Parameters.AddWithValue("$length", length);
        command.Parameters.AddWithValue("$lastWrite", lastWriteTicks);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<byte[]> ReadBytesAsync(
        string path,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[length];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (count == 0)
                break;
            read += count;
        }
        return read == buffer.Length ? buffer : buffer[..read];
    }

    private static IEnumerable<string> GetLogPaths(Game game)
    {
        var installPath = Path.GetFullPath(game.InstallPath);
        var names = new[]
        {
            SafePathSegment(game.Name),
            SafePathSegment(Path.GetFileNameWithoutExtension(game.ExecutablePath))
        }.Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var localLow = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow");

        yield return Path.Combine(installPath, "output_log.txt");
        foreach (var name in names)
        {
            yield return Path.Combine(installPath, "Saved", "Logs", name + ".log");
            yield return Path.Combine(installPath, "logs", name + ".log");
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Godot", "app_userdata", name, "logs", "godot.log");
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Godot", "app_userdata", name, "logs", "Godot.log");
            yield return Path.Combine(localLow, name, "Player-prev.log");
            foreach (var company in GetBoundedDirectories(localLow, 256))
            {
                var productDirectory = Path.Combine(company, name);
                yield return Path.Combine(productDirectory, "Player.log");
                yield return Path.Combine(productDirectory, "Player-prev.log");
                foreach (var report in GetLatestCrashReports(productDirectory, "error.log", 2))
                    yield return report;
            }
        }

        foreach (var loaderLog in new[]
                 {
                     Path.Combine(installPath, "BepInEx", "LogOutput.log"),
                     Path.Combine(installPath, "BepInEx", "LogOutput.txt"),
                     Path.Combine(installPath, "MelonLoader", "Latest.log"),
                     Path.Combine(installPath, "MelonLoader", "Logs", "Latest.log"),
                     Path.Combine(installPath, "GodotModLoader", "logs", "latest.log"),
                     Path.Combine(installPath, "GodotModLoader", "logs", "godot.log"),
                     Path.Combine(installPath, "Saved", "Logs", "Unreal.log"),
                     Path.Combine(installPath, "Saved", "Logs", "Game.log"),
                     Path.Combine(
                         Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                         SafePathSegment(game.Name), "Saved", "Logs", "Unreal.log")
                 })
        {
            yield return loaderLog;
        }

        foreach (var report in GetLatestCrashReports(Path.Combine(installPath, "Saved", "Crashes"),
                     "CrashContext.runtime-xml", 2))
            yield return report;
        foreach (var name in names)
        {
            var localCrashRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                name, "Saved", "Crashes");
            foreach (var report in GetLatestCrashReports(localCrashRoot, "CrashContext.runtime-xml", 2))
                yield return report;
        }
    }

    private static IEnumerable<string> GetLatestCrashReports(
        string directory,
        string fileName,
        int maxReports)
    {
        if (!Directory.Exists(directory))
            yield break;
        string[] reports;
        try
        {
            reports = Directory.GetDirectories(directory)
                .OrderByDescending(path => Directory.GetLastWriteTimeUtc(path))
                .Take(maxReports)
                .Select(path => Path.Combine(path, fileName))
                .Where(File.Exists)
                .ToArray();
        }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        foreach (var report in reports)
            yield return report;
    }

    private static IEnumerable<string> GetBoundedDirectories(string path, int limit)
    {
        if (!Directory.Exists(path))
            yield break;
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(path)
                .OrderBy(directory => directory, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToArray();
        }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        foreach (var directory in directories)
            yield return directory;
    }

    private static string SafePathSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Trim().Where(character =>
            !invalid.Contains(character) && character is not '/' and not '\\').ToArray());
        return safe is "." or ".." ? string.Empty : safe;
    }

    private static bool IsDiagnosticLine(string line) =>
        ErrorPattern().IsMatch(line);

    private static DiagnosticEvent AnalyzeLine(
        Game game,
        IReadOnlyList<Mod> mods,
        string logPath,
        int lineNumber,
        string rawLine,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks,
        ModConflictCheckRecord? conflicts,
        ModLoadOrderRecord? loadOrder)
    {
        var line = rawLine.Trim();
        if (line.Length > MaxTechnicalLineLength)
            line = line[..MaxTechnicalLineLength];

        var matchedMods = mods.Where(mod =>
            ContainsExactIdentifier(line, mod.Name)
            || ContainsExactIdentifier(line, Path.GetFileNameWithoutExtension(mod.ArchivePath)))
            .ToArray();
        var fileName = MissingFilePattern().Match(line);
        var missingDependency = fileName.Success
            ? dependencyChecks?.SelectMany(record => record.Results)
                .FirstOrDefault(result =>
                    result.Status == ModDependencyCheckStatus.Missing
                    && result.Confidence == ModIdentityConfidence.Confirmed
                    && result.TargetKind is ModDependencyTargetKind.Assembly or ModDependencyTargetKind.Library
                    && IsSameMissingFile(result.TargetIdentifier, fileName.Groups["file"].Value))
            : null;
        if (missingDependency?.DeclaringModId is { } declaringModId
            && matchedMods.All(mod => mod.Id != declaringModId))
        {
            matchedMods = matchedMods.Concat(mods.Where(mod => mod.Id == declaringModId)).ToArray();
        }
        var relatedConflict = line.Contains("conflict", StringComparison.OrdinalIgnoreCase)
            ? conflicts?.Findings.FirstOrDefault(finding =>
                finding.IsActiveConflict
                && finding.Confidence == ModConflictConfidence.High
                && finding.State is ModConflictState.FileConflict or ModConflictState.DeclaredConflict
                && finding.ModIds.Any(id => matchedMods.Any(mod => mod.Id == id)))
            : null;
        var relatedOrderIssue = line.Contains("order", StringComparison.OrdinalIgnoreCase)
            || line.Contains("kolejno", StringComparison.OrdinalIgnoreCase)
                ? loadOrder?.Issues.FirstOrDefault(issue =>
                    issue.ModIds.Any(id => matchedMods.Any(mod => mod.Id == id)))
                : null;
        var kind = fileName.Success
            ? DiagnosticProblemKind.MissingFile
            : CorruptPackagePattern().IsMatch(line)
                ? DiagnosticProblemKind.CorruptFile
                : LoaderFailurePattern().IsMatch(line)
                    ? DiagnosticProblemKind.LoaderFailure
                    : PluginFailurePattern().IsMatch(line)
                        ? DiagnosticProblemKind.PluginLoadFailure
                        : DiagnosticProblemKind.GameLogError;

        var cause = missingDependency is not null
            ? $"Log i aktualny MECHANIZM CHECK wskazują tę samą brakującą bibliotekę zadeklarowaną przez mod „{mods.FirstOrDefault(mod => mod.Id == missingDependency.DeclaringModId)?.Name ?? "nieznany"}”."
            : relatedConflict is not null
                ? "Log wymienia konflikt, a WALKI potwierdza aktywny konflikt obejmujący wskazany mod; związek przyczynowy pozostaje prawdopodobny."
                : relatedOrderIssue is not null
                    ? $"Log wymienia kolejność, a SORT ma pasujący problem: {relatedOrderIssue.Reason}"
            : kind switch
        {
            DiagnosticProblemKind.MissingFile when fileName.Groups["file"].Success =>
                $"Log gry lub loadera jednoznacznie zgłasza brak pliku „{fileName.Groups["file"].Value}”.",
            DiagnosticProblemKind.MissingFile =>
                "Log zgłasza brak pliku lub biblioteki; jej dokładna nazwa nie jest dostępna.",
            DiagnosticProblemKind.CorruptFile =>
                "Log zgłasza błąd odczytu albo nieprawidłową strukturę pakietu; nie potwierdza, który plik jest uszkodzony.",
            DiagnosticProblemKind.LoaderFailure =>
                "Log wskazuje błąd inicjalizacji lub działania mod loadera; nie ustala jeszcze przyczyny źródłowej.",
            DiagnosticProblemKind.PluginLoadFailure =>
                "Log zgłasza niepowodzenie ładowania pluginu; sama zbieżność nazwy nie dowodzi winy moda.",
            _ => "W logu wykryto błąd, ale dostępny wpis nie potwierdza jego przyczyny."
        };
        var confidence = missingDependency is not null
            ? DiagnosticCauseConfidence.Confirmed
            : relatedConflict is not null || relatedOrderIssue is not null
                ? DiagnosticCauseConfidence.Probable
            : kind == DiagnosticProblemKind.MissingFile && fileName.Groups["file"].Success
            ? DiagnosticCauseConfidence.Confirmed
            : matchedMods.Length > 0 && kind == DiagnosticProblemKind.PluginLoadFailure
                ? DiagnosticCauseConfidence.Probable
                : DiagnosticCauseConfidence.Unknown;
        var recommendations = kind switch
        {
            DiagnosticProblemKind.MissingFile =>
                new[] { "Sprawdź, który loader lub mod deklaruje tę bibliotekę; nie instaluj jej automatycznie.", "Ponów CHECK i zweryfikuj pliki przez Relay." },
            DiagnosticProblemKind.CorruptFile =>
                new[] { "Porównaj wskazany plik z archiwum moda i wynikiem SHIELD.", "Nie nadpisuj zmienionych plików gry; użyj wyłącznie dostępnego, zweryfikowanego odzyskiwania." },
            DiagnosticProblemKind.LoaderFailure =>
                new[] { "Sprawdź dokładną wersję loadera oraz zgodność z grą.", "Uruchom CHECK dla modów i loadera; Relay nie zmieni konfiguracji automatycznie." },
            DiagnosticProblemKind.PluginLoadFailure =>
                new[] { "Zweryfikuj wskazany plugin, jego wymagania i wynik SHIELD.", "Porównaj błąd z MECHANIZM, WALKI i SORT przed zmianą aktywności." },
            _ =>
                new[] { "Sprawdź wpis w źródłowym logu i powiązane wyniki Relay.", "Nie wyciągaj wniosków o winie moda bez dodatkowych dowodów." }
        };

        var safeLine = DiagnosticTextSanitizer.Sanitize(line);
        var normalizedSource = Path.GetFullPath(logPath);
        var evidence = new List<DiagnosticEvidence>
        {
            new()
            {
                Source = normalizedSource,
                Path = normalizedSource,
                Description = $"Wpis logu, linia {lineNumber} w analizowanym fragmencie.",
                TechnicalDetails = safeLine
            }
        };
        if (missingDependency is not null)
        {
            evidence.Add(new DiagnosticEvidence
            {
                Source = "MECHANIZM CHECK",
                Description = missingDependency.Reason,
                TechnicalDetails = $"{missingDependency.TargetKind}: {missingDependency.TargetIdentifier}"
            });
        }
        if (relatedConflict is not null)
        {
            evidence.Add(new DiagnosticEvidence
            {
                Source = "WALKI",
                Description = relatedConflict.Reason,
                TechnicalDetails = string.Join(", ", relatedConflict.ProblemPaths)
            });
        }
        if (relatedOrderIssue is not null)
        {
            evidence.Add(new DiagnosticEvidence
            {
                Source = "SORT",
                Description = relatedOrderIssue.Reason
            });
        }
        return new DiagnosticEvent
        {
            Id = string.Empty,
            Kind = kind,
            GameId = game.Id,
            GameName = game.Name,
            ModIds = matchedMods.Select(mod => mod.Id).ToArray(),
            ModNames = matchedMods.Select(mod => mod.Name).ToArray(),
            Source = normalizedSource,
            WhatHappened = matchedMods.Length == 0
                ? $"Wykryto błąd w logu {Path.GetFileName(logPath)}."
                : $"Wpis błędu wymienia: {string.Join(", ", matchedMods.Select(mod => mod.Name))}.",
            Cause = cause,
            Confidence = confidence,
            Consequences = "Wskazany błąd może uniemożliwić uruchomienie gry, loadera lub pluginu; log sam nie potwierdza zakresu skutków.",
            Evidence = evidence,
            PossibleSolutions = recommendations,
            IsRecoverable = false,
            TechnicalDetails = safeLine,
            OccurredAt = DateTimeOffset.UtcNow
        };
    }

    private static bool ContainsExactIdentifier(string text, string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.Trim().Length < 3)
            return false;
        return Regex.IsMatch(
            text,
            $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(identifier.Trim())}(?![\p{{L}}\p{{N}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(10));
    }

    private static bool IsSameMissingFile(string? identifier, string fileName)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return false;
        var identifierFile = Path.GetFileName(identifier.Trim().Trim('"', '\''));
        return string.Equals(identifierFile, fileName, StringComparison.OrdinalIgnoreCase);
    }

    private static DiagnosticEvent Sanitize(DiagnosticEvent diagnostic)
    {
        static string Clean(string value) => DiagnosticTextSanitizer.Sanitize(value);
        return diagnostic with
        {
            GameName = Clean(diagnostic.GameName),
            ModNames = diagnostic.ModNames.Select(Clean).ToArray(),
            Source = Clean(diagnostic.Source),
            WhatHappened = Clean(diagnostic.WhatHappened),
            Cause = Clean(diagnostic.Cause),
            Consequences = Clean(diagnostic.Consequences),
            TechnicalDetails = Clean(diagnostic.TechnicalDetails),
            Evidence = diagnostic.Evidence.Select(item => item with
            {
                Source = Clean(item.Source),
                Description = Clean(item.Description),
                Path = item.Path is null ? null : Clean(item.Path),
                TechnicalDetails = item.TechnicalDetails is null ? null : Clean(item.TechnicalDetails)
            }).ToArray(),
            PossibleSolutions = diagnostic.PossibleSolutions.Select(Clean).ToArray()
        };
    }

    private static string CreateSignature(DiagnosticEvent diagnostic)
    {
        var material = string.Join('|',
            diagnostic.GameId?.ToString("N") ?? "relay",
            diagnostic.Kind,
            diagnostic.Source,
            diagnostic.TechnicalDetails,
            string.Join(',', diagnostic.ModIds.Order()));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    [GeneratedRegex(@"(?i)\b(error|exception|fatal|failed to load|failed loading|could not load|unable to load|missing required|not found|failed to read|invalid (?:pak|pck|utoc|ucas|archive)|corrupt|incompatible version)\b")]
    private static partial Regex ErrorPattern();

    [GeneratedRegex(@"(?i)(?:FileNotFoundException|Could not load file or assembly|Unable to load DLL|missing required (?:file|library|assembly))[^'\r\n]*['""]?(?<file>[^'""\s:;,]+\.(?:dll|so|dylib|pak|pck|utoc|ucas))['""]?")]
    private static partial Regex MissingFilePattern();

    [GeneratedRegex(@"(?i)\b(?:corrupt|invalid|failed to read|failed to mount|could not mount)\b.*\b(?:pak|pck|utoc|ucas|archive|package)\b|\b(?:pak|pck|utoc|ucas|archive|package)\b.*\b(?:corrupt|invalid|failed to read|failed to mount|could not mount)\b")]
    private static partial Regex CorruptPackagePattern();

    [GeneratedRegex(@"(?i)\b(?:BepInEx|MelonLoader|GodotModLoader|GDWeave|UnityModManager)\b.*\b(?:error|exception|failed|fatal|not found|missing|incompatible|requires)\b")]
    private static partial Regex LoaderFailurePattern();

    [GeneratedRegex(@"(?i)\b(?:plugin|mod|HarmonyX?)\b.*\b(?:failed to load|failed loading|could not load|unable to load|exception|error|incompatible)\b|\b(?:failed to load|failed loading|could not load|unable to load)\b.*\b(?:plugin|mod|HarmonyX?)\b")]
    private static partial Regex PluginFailurePattern();
}
