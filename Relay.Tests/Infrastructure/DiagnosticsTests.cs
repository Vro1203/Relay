using Microsoft.Data.Sqlite;
using Relay.App.ViewModels;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Logging;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class DiagnosticsTests
{
    [Theory]
    [InlineData("{\"api_key\":\"fixture-secret\"}")]
    [InlineData("{\"password\":\"fixture secret with spaces\"}")]
    [InlineData("{\"client_secret\":\"fixture \\\"quoted\\\" secret\"}")]
    [InlineData("password='fixture secret with spaces'")]
    [InlineData("password=\"fixture secret with spaces")]
    [InlineData("Authorization: Basic Zml4dHVyZS1zZWNyZXQ=")]
    [InlineData("{\"Authorization\":\"Bearer fixture-secret\"}")]
    public void DiagnosticRedactionRemovesQuotedSecretsAndAuthorization(string input)
    {
        var result = DiagnosticTextSanitizer.Sanitize(input);

        Assert.Contains("[REDACTED]", result, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Zml4dHVyZS1zZWNyZXQ=", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileLoggerDoesNotPersistQuotedSecrets()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new FileOperationLogger(paths).WriteAsync(
                "ERROR", "Request failed {\"password\":\"fixture secret with spaces\"}");

            var output = await File.ReadAllTextAsync(paths.LogPath);
            Assert.Contains("[REDACTED]", output, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("with spaces", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameLogAnalysis_ClassifiesEvidenceAndRedactsSecrets()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var game = CreateGame(root, "Unity Fixture");
            var logPath = Path.Combine(game.InstallPath, "BepInEx", "LogOutput.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            await File.WriteAllTextAsync(logPath,
                "[Error: BepInEx] Could not load file or assembly 'MissingHarmony.dll'\n"
                + "[Error: Unity] Failed to load plugin Fixture Mod\n"
                + "[Error: CONNECT] request failed api_key=fixture-secret\n");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Fixture Mod",
                ArchivePath = Path.Combine(root, "FixtureMod.zip")
            };
            var diagnostics = new DiagnosticsService(paths);

            var result = await diagnostics.AnalyzeGameLogsAsync(game, [mod]);
            Assert.Equal(1, result.FilesScanned);
            var missing = Assert.Single(result.Events,
                item => item.Kind == DiagnosticProblemKind.MissingFile);
            var plugin = Assert.Single(result.Events,
                item => item.Kind == DiagnosticProblemKind.PluginLoadFailure);

            Assert.Equal(DiagnosticCauseConfidence.Confirmed, missing.Confidence);
            Assert.Contains("MissingHarmony.dll", missing.Cause, StringComparison.Ordinal);
            Assert.Equal([mod.Id], plugin.ModIds);
            Assert.Equal(DiagnosticCauseConfidence.Probable, plugin.Confidence);
            Assert.DoesNotContain("fixture-secret", result.Events
                .SelectMany(item => item.Evidence)
                .Select(item => item.TechnicalDetails ?? string.Empty)
                .Aggregate(string.Empty, (current, value) => current + value), StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameLogAnalysis_ProcessesOnlyNewAppendedBytesAndDeduplicatesFindings()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var game = CreateGame(root, "Godot Fixture");
            var logPath = Path.Combine(game.InstallPath, "GodotModLoader", "logs", "latest.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            await File.WriteAllTextAsync(logPath, "ERROR: Failed to load mod Fixture Mod\n");
            var diagnostics = new DiagnosticsService(paths);
            var first = await diagnostics.AnalyzeGameLogsAsync(game, []);
            Assert.Equal(1, first.FilesScanned);
            var second = await diagnostics.AnalyzeGameLogsAsync(game, []);
            await File.AppendAllTextAsync(logPath, "ERROR: Failed to load mod Fixture Mod\n");
            var third = await diagnostics.AnalyzeGameLogsAsync(game, []);

            Assert.Single(first.Events);
            Assert.Empty(second.Events);
            Assert.Single(third.Events);
            Assert.Equal(first.Events[0].Id, third.Events[0].Id);
            Assert.Single(await diagnostics.GetActiveEventsAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameLogAnalysis_DoesNotAdvancePastFindingsWhenPerScanLimitIsReached()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var game = CreateGame(root, "Cursor Limit Fixture");
            var logPath = Path.Combine(game.InstallPath, "output_log.txt");
            var lines = Enumerable.Range(1, 60)
                .Select(index => $"FileNotFoundException: Could not load file or assembly 'Missing{index:D2}.dll'")
                .ToArray();
            await File.WriteAllLinesAsync(logPath, lines);
            var diagnostics = new DiagnosticsService(paths);

            var first = await diagnostics.AnalyzeGameLogsAsync(game, []);
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT ByteOffset FROM DiagnosticsLogCursors WHERE GameId = $gameId;";
                command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                var cursorOffset = Convert.ToInt64(await command.ExecuteScalarAsync());
                var expectedOffset = System.Text.Encoding.UTF8.GetByteCount(
                    string.Join(Environment.NewLine, lines.Take(50)) + Environment.NewLine);
                Assert.Equal(expectedOffset, cursorOffset);
            }
            var second = await diagnostics.AnalyzeGameLogsAsync(game, []);

            Assert.Equal(50, first.Events.Count);
            var observed = first.Events.Concat(second.Events).ToArray();
            Assert.Equal(
                Enumerable.Range(1, 60).Select(index => $"Missing{index:D2}.dll"),
                observed.Select(item => item.Cause.Split('„').Last().Split('”').First()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameLogAnalysis_RecognizesLegacyUnityOutputLogAtInstallRoot()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var game = CreateGame(root, "Legacy Unity Fixture");
            var logPath = Path.Combine(game.InstallPath, "output_log.txt");
            await File.WriteAllTextAsync(logPath, "Error: Failed to load plugin Fixture Mod\n");

            var result = await new DiagnosticsService(paths).AnalyzeGameLogsAsync(game, []);

            Assert.Equal(1, result.FilesScanned);
            Assert.Equal(logPath, Assert.Single(result.Events).Evidence[0].Path);
            Assert.Equal(DiagnosticProblemKind.PluginLoadFailure, result.Events[0].Kind);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameLogAnalysis_BoundsLargeReadsAndSkipsStaleLogs()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var game = CreateGame(root, "Large Fixture");
            var logPath = Path.Combine(game.InstallPath, "Saved", "Logs", "Large Fixture.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var line = "ERROR: game log failure\n";
            await File.WriteAllTextAsync(logPath, string.Concat(Enumerable.Repeat(line, 40_000)));
            var diagnostics = new DiagnosticsService(paths);

            var large = await diagnostics.AnalyzeGameLogsAsync(game, []);
            File.SetLastWriteTimeUtc(logPath, DateTime.UtcNow.AddDays(-31));
            var stale = await diagnostics.AnalyzeGameLogsAsync(game, []);

            Assert.Equal(512 * 1024, large.BytesRead);
            Assert.True(large.Events.Count <= 50);
            Assert.Equal(0, stale.FilesScanned);
            Assert.Equal(0, stale.BytesRead);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameLogAnalysis_CorrelatesOnlyMatchingConfirmedMissingLibraryEvidence()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var game = CreateGame(root, "Unity Dependency Fixture");
            var logPath = Path.Combine(game.InstallPath, "BepInEx", "LogOutput.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            await File.WriteAllTextAsync(logPath,
                "[Error: BepInEx] Could not load file or assembly 'MissingHarmony.dll'\n");
            var mod = new Mod { GameId = game.Id, Name = "Fixture Mod" };
            var check = new ModDependencyCheckRecord
            {
                GameId = game.Id,
                SourceModId = mod.Id,
                CheckedAt = DateTimeOffset.UtcNow,
                Results =
                [
                    new ModDependencyCheckResult
                    {
                        GameId = game.Id,
                        RootModId = mod.Id,
                        DeclaringModId = mod.Id,
                        Status = ModDependencyCheckStatus.Missing,
                        Kind = ModDependencyKind.Required,
                        TargetKind = ModDependencyTargetKind.Assembly,
                        TargetIdentifier = "MissingHarmony.dll",
                        RawDeclaration = "MissingHarmony.dll",
                        Source = "fixture manifest",
                        Confidence = ModIdentityConfidence.Confirmed,
                        AnalysisStatus = ModDependencyAnalysisStatus.Succeeded,
                        Reason = "Declared assembly is not available.",
                        IsProblem = true
                    }
                ]
            };

            var result = await new DiagnosticsService(paths)
                .AnalyzeGameLogsAsync(game, [mod], [check]);
            var finding = Assert.Single(result.Events);

            Assert.Equal(DiagnosticCauseConfidence.Confirmed, finding.Confidence);
            Assert.Contains("MECHANIZM CHECK", finding.Cause, StringComparison.Ordinal);
            Assert.Contains(mod.Id, finding.ModIds);
            Assert.Contains(finding.Evidence, item => item.Source == "MECHANIZM CHECK");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GameLogAnalysis_DistinguishesCorruptPackageAndUnknownCause()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var game = CreateGame(root, "Unreal Fixture");
            var logPath = Path.Combine(game.InstallPath, "Saved", "Logs", "Unreal.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            await File.WriteAllTextAsync(logPath,
                "Error: Failed to mount corrupt PAK package Fixture.pak\n"
                + "Error: BepInEx incompatible version 5.4.0; requires 6.0.0.\n"
                + "Error: Something failed unexpectedly.\n");

            var result = await new DiagnosticsService(paths).AnalyzeGameLogsAsync(game, []);

            Assert.Contains(result.Events, item => item.Kind == DiagnosticProblemKind.CorruptFile);
            Assert.Contains(result.Events, item => item.Kind == DiagnosticProblemKind.LoaderFailure);
            var unknown = Assert.Single(result.Events,
                item => item.Kind == DiagnosticProblemKind.GameLogError);
            Assert.Equal(DiagnosticCauseConfidence.Unknown, unknown.Confidence);
            Assert.Contains("nie potwierdza", unknown.Cause, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Diagnostics_StoresAndAcknowledgesEventsAndPerformanceSamples()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var diagnostics = new DiagnosticsService(paths);
            var recorded = await diagnostics.RecordEventAsync(new DiagnosticEvent
            {
                Id = string.Empty,
                Kind = DiagnosticProblemKind.BackupFailure,
                GameName = "Fixture",
                Source = "BACKUP",
                WhatHappened = "Nie udało się wykonać kopii.",
                Cause = "Kontrolowana awaria testowa.",
                Consequences = "Test izolowany.",
                PossibleSolutions = ["Sprawdź dostępne miejsce."]
            });
            await diagnostics.RecordPerformanceAsync(new DiagnosticsPerformanceSample
            {
                Operation = "TEST",
                Stage = "Fixture",
                StartedAt = DateTimeOffset.UtcNow,
                DurationMilliseconds = 12.5,
                DiskBytesRead = 64
            });

            Assert.Equal(RelayApplicationInfo.Version, recorded.ApplicationVersion);
            Assert.Equal(RelayApplicationInfo.BuildConfiguration, recorded.BuildConfiguration);
            Assert.False(Assert.Single(await diagnostics.GetActiveEventsAsync()).IsRead);
            Assert.True(await diagnostics.AcknowledgeAsync(recorded.Id));
            Assert.True(Assert.Single(await diagnostics.GetActiveEventsAsync()).IsRead);
            Assert.True(await diagnostics.ResolveAsync(recorded.Id));
            Assert.Empty(await diagnostics.GetActiveEventsAsync());
            var sample = Assert.Single(await diagnostics.GetRecentPerformanceAsync());
            Assert.Equal("TEST", sample.Operation);
            Assert.Equal(12.5, sample.DurationMilliseconds);
            Assert.Equal(64, sample.DiskBytesRead);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("SQLite update", DiagnosticProblemKind.SqliteFailure)]
    [InlineData("mod install", DiagnosticProblemKind.InstallationFailure)]
    [InlineData("mod update", DiagnosticProblemKind.UpdateFailure)]
    [InlineData("BACKUP copy", DiagnosticProblemKind.BackupFailure)]
    [InlineData("ROLLBACK deployment", DiagnosticProblemKind.RollbackFailure)]
    [InlineData("CONNECT API", DiagnosticProblemKind.ApiFailure)]
    public async Task OperationErrorHandler_PersistsActualFailureWithoutExposingSecrets(
        string context,
        DiagnosticProblemKind expectedKind)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var diagnostics = new DiagnosticsService(paths);
            var logger = new FileOperationLogger(paths);
            var handler = new OperationErrorHandler(logger, diagnostics);

            await handler.HandleAsync(
                new InvalidOperationException("Request failed api_key=fixture-secret"),
                context);

            var finding = Assert.Single(await diagnostics.GetActiveEventsAsync());
            Assert.Equal(expectedKind, finding.Kind);
            Assert.Equal(DiagnosticCauseConfidence.Unknown, finding.Confidence);
            Assert.DoesNotContain("fixture-secret", finding.TechnicalDetails, StringComparison.Ordinal);
            var savedLog = await File.ReadAllTextAsync(paths.LogPath);
            Assert.DoesNotContain("fixture-secret", savedLog, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", savedLog, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DiagnosticNotification_UsesEvidenceSpecificTitleAndRecommendations()
    {
        var notification = new RelayNotification(
            "loader",
            "A plugin failed to load.",
            DateTimeOffset.UtcNow,
            "Fixture Mod")
        {
            Diagnostic = new DiagnosticEvent
            {
                Id = "fixture",
                Kind = DiagnosticProblemKind.PluginLoadFailure,
                GameName = "Fixture",
                ModNames = ["Fixture Mod"],
                Source = "Player.log",
                WhatHappened = "Log reports a plugin load failure.",
                Cause = "The log names the plugin but does not prove root cause.",
                Confidence = DiagnosticCauseConfidence.Probable,
                Consequences = "The plugin may not load.",
                PossibleSolutions = ["Check its declared requirements."]
            }
        };

        var presentation = RelayNotificationContentGenerator.Create(notification);

        Assert.Equal("Nie udało się załadować moda", presentation.Title);
        Assert.Contains("Prawdopodobna przyczyna", presentation.WhatHappened, StringComparison.Ordinal);
        Assert.Contains("Check its declared requirements.", presentation.RecommendedAction, StringComparison.Ordinal);
    }

    private static async Task<AppDataPaths> InitializeAsync(string root)
    {
        var paths = new AppDataPaths(root);
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        return paths;
    }

    private static Game CreateGame(string root, string name)
    {
        var installPath = Path.Combine(root, name);
        Directory.CreateDirectory(installPath);
        return new Game
        {
            Name = name,
            InstallPath = installPath,
            EngineStatus = name.Contains("Godot", StringComparison.Ordinal) ? "GE" : "UN"
        };
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "RelayDiagnosticsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
