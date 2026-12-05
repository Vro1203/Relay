using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Logging;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class DependencyNotificationTests
{
    [Fact]
    public async Task Notifications_ClassifyDeduplicatePersistAcknowledgeAndResolve()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture game", InstallPath = root };
            var mod = new Mod { GameId = game.Id, Name = "Fixture mod", Status = "AKTYWNY" };
            mod = WithAnalysis(mod, ModDependencyAnalysisStatus.Succeeded);
            var disabled = new Mod { GameId = game.Id, Name = "Disabled mod", Status = "WYŁĄCZONY" };
            disabled = WithAnalysis(disabled, ModDependencyAnalysisStatus.Succeeded);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            await repository.UpsertAsync(disabled);
            var snapshot = await SnapshotAsync(paths, game, [mod, disabled]);
            var results = new[]
            {
                Result(game, mod, "missing-mod", ModDependencyCheckStatus.Missing),
                Result(game, mod, "missing-library", ModDependencyCheckStatus.Missing, targetKind: ModDependencyTargetKind.Library),
                Result(game, mod, "disabled", ModDependencyCheckStatus.Disabled),
                Result(game, mod, "version", ModDependencyCheckStatus.VersionMismatch),
                Result(game, mod, "version", ModDependencyCheckStatus.VersionMismatch) with { RequiredVersion = "2.0.0" },
                Result(game, mod, "version", ModDependencyCheckStatus.VersionMismatch) with { Source = "other-manifest" },
                Result(game, mod, "loader", ModDependencyCheckStatus.Missing, targetKind: ModDependencyTargetKind.Loader),
                Result(game, mod, "game-version", ModDependencyCheckStatus.VersionMismatch, kind: ModDependencyKind.GameVersion),
                Result(game, mod, "optional", ModDependencyCheckStatus.OptionalMissing, kind: ModDependencyKind.Optional, problem: false),
                Result(game, mod, "optional-version", ModDependencyCheckStatus.VersionMismatch, kind: ModDependencyKind.Optional),
                Result(game, mod, "ambiguous", ModDependencyCheckStatus.Ambiguous),
                Result(game, mod, "unknown", ModDependencyCheckStatus.Unknown),
                Result(game, mod, "transitive", ModDependencyCheckStatus.Missing, depth: 1)
            };
            var service = CreateService(paths);
            var records = new[]
            {
                Record(game, mod, [.. results, results[0]], snapshot),
                Record(game, disabled, [Result(game, disabled, "ignored", ModDependencyCheckStatus.Missing)], snapshot)
            };
            var notifications = await service.SynchronizeAsync(game, [mod, disabled], records);
            Assert.Equal(results.Length - 2, notifications.Count);
            Assert.All(notifications.Where(item => item.Result!.TargetIdentifier is "missing-mod" or "missing-library"
                or "disabled" or "version" or "loader" or "game-version"),
                item => Assert.Equal(DependencyNotificationSeverity.High, item.Severity));
            Assert.Equal(DependencyNotificationSeverity.Low, notifications.Single(item => item.Result!.TargetIdentifier == "optional").Severity);
            Assert.Equal(DependencyNotificationSeverity.Medium, notifications.Single(item => item.Result!.TargetIdentifier == "optional-version").Severity);
            Assert.DoesNotContain(notifications, item =>
                item.Result!.TargetIdentifier is "ambiguous" or "unknown");
            Assert.Equal(DependencyNotificationSeverity.High,
                notifications.Single(item => item.Result!.TargetIdentifier == "transitive").Severity);
            Assert.DoesNotContain(notifications, item => item.ModId == disabled.Id);
            Assert.Equal(3, notifications.Count(item => item.Result!.TargetIdentifier == "version"));

            var target = notifications.Single(item => item.Result!.TargetIdentifier == "missing-mod");
            Assert.True(await service.AcknowledgeAsync(target.Id, target.UpdatedAt));
            var reopened = CreateService(paths);
            target = (await reopened.GetAllAsync()).Single(item => item.Id == target.Id);
            Assert.True(target.IsRead);
            Assert.True(target.IsActive);
            var unchanged = await reopened.SynchronizeAsync(game, [mod, disabled], records);
            Assert.Equal(results.Length - 2, unchanged.Count);
            Assert.True(unchanged.Single(item => item.Id == target.Id).IsRead);

            var changed = results[0] with { Status = ModDependencyCheckStatus.Disabled, Reason = "Dependency disabled." };
            var changedRecords = new[] { Record(game, mod, [changed], snapshot), Record(game, disabled, [], snapshot) };
            var updated = await reopened.SynchronizeAsync(game, [mod, disabled], changedRecords);
            var changedNotification = updated.Single(item => item.Id == target.Id);
            Assert.False(changedNotification.IsRead);
            Assert.True(changedNotification.IsActive);
            Assert.Equal(ModDependencyCheckStatus.Disabled, changedNotification.Result!.Status);
            Assert.False(await reopened.AcknowledgeAsync(target.Id, target.UpdatedAt));
            Assert.All(updated.Where(item => item.Id != target.Id), item => Assert.False(item.IsActive));

            var incomplete = Result(game, mod, null, ModDependencyCheckStatus.Unknown,
                kind: ModDependencyKind.Analysis);
            updated = await reopened.SynchronizeAsync(game, [mod, disabled],
                [Record(game, mod, [incomplete], snapshot), Record(game, disabled, [], snapshot)]);
            Assert.True(updated.Single(item => item.Id == target.Id).IsActive);
            var unanalyzed = incomplete with
            {
                AnalysisStatus = ModDependencyAnalysisStatus.NotAnalyzed,
                IsProblem = false,
                Reason = "Dependency analysis is not available."
            };
            updated = await reopened.SynchronizeAsync(game, [mod, disabled],
                [Record(game, mod, [unanalyzed], snapshot), Record(game, disabled, [], snapshot)]);
            Assert.True(updated.Single(item => item.Id == target.Id).IsActive);
            updated = await reopened.SynchronizeAsync(game, [mod, disabled],
                [Record(game, mod, [], snapshot), Record(game, disabled, [], snapshot)]);
            Assert.False(updated.Single(item => item.Id == target.Id).IsActive);
            Assert.False(updated.Single(item => item.Id == target.Id).IsRead);

            var reactivated = await reopened.SynchronizeAsync(game, [mod, disabled], records);
            Assert.True(reactivated.Single(item => item.Id == target.Id).IsActive);
            Assert.False(reactivated.Single(item => item.Id == target.Id).IsRead);
            await repository.UpsertAsync(mod with { Name = "Changed" });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.SynchronizeAsync(game, [mod, disabled], records));
            Assert.True((await reopened.GetAllAsync()).Single(item => item.Id == target.Id).IsActive);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.SynchronizeAsync(game, [mod, disabled],
                    [Record(game, mod, [], ""), Record(game, disabled, [], "")]));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Startup_RemovesOnlyObsoleteDependencyAnalysisAlerts()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture game", InstallPath = root };
            var mod = new Mod { GameId = game.Id, Name = "Fixture mod", Status = "AKTYWNY" };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            await new SqliteModRepository(paths).UpsertAsync(mod);
            var analysis = Result(game, mod, null, ModDependencyCheckStatus.Unknown, kind: ModDependencyKind.Analysis) with
            {
                RequiredVersion = null,
                Source = string.Empty,
                Confidence = ModIdentityConfidence.Unknown
            };
            var notifications = new[]
            {
                ("legacy-resolved", analysis with { AnalysisStatus = ModDependencyAnalysisStatus.NotAnalyzed }, false, true),
                ("legacy-active", analysis with { AnalysisStatus = ModDependencyAnalysisStatus.Unknown }, true, false),
                ("legacy-analyzing", analysis with { AnalysisStatus = ModDependencyAnalysisStatus.Analyzing }, true, false),
                ("failed-analysis", analysis with { AnalysisStatus = ModDependencyAnalysisStatus.AnalysisFailed }, true, true),
                ("resolved-requirement", Result(game, mod, "required-mod", ModDependencyCheckStatus.Missing), false, true)
            };
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                var now = DateTimeOffset.UtcNow.ToString("O");
                foreach (var (id, result, active, read) in notifications)
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        INSERT INTO DependencyNotifications
                            (Id, GameId, ModId, PayloadJson, Signature, IsActive, IsRead, FirstSeenAt, UpdatedAt)
                        VALUES ($id, $game, $mod, $payload, $id, $active, $read, $now, $now);
                        """;
                    command.Parameters.AddWithValue("$id", id);
                    command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                    command.Parameters.AddWithValue("$mod", mod.Id.ToString("D"));
                    command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(new
                    {
                        GameName = game.Name,
                        ModName = mod.Name,
                        Severity = DependencyNotificationSeverity.Unknown,
                        Result = result
                    }, jsonOptions));
                    command.Parameters.AddWithValue("$active", active);
                    command.Parameters.AddWithValue("$read", read);
                    command.Parameters.AddWithValue("$now", now);
                    await command.ExecuteNonQueryAsync();
                }
            }

            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var remaining = await CreateService(paths).GetAllAsync();
            Assert.Collection(remaining,
                item =>
                {
                    Assert.Equal("failed-analysis", item.Id);
                    Assert.True(item.IsActive);
                    Assert.True(item.IsRead);
                },
                item =>
                {
                    Assert.Equal("resolved-requirement", item.Id);
                    Assert.False(item.IsActive);
                    Assert.True(item.IsRead);
                });

            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            Assert.Equal(remaining, await CreateService(paths).GetAllAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Background_EvaluatesWithoutWritingCheckResultsAndSkipsBusyGames()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var repository = new SqliteModRepository(paths);
            var game = new Game { Name = "Background fixture", InstallPath = root, EngineName = "Godot" };
            await games.UpsertAsync(game);
            var modId = Guid.NewGuid();
            var archiveDirectory = Path.Combine(root, "warehouse");
            Directory.CreateDirectory(archiveDirectory);
            var archive = Path.Combine(archiveDirectory, "fixture.zip");
            await File.WriteAllTextAsync(archive, "fixture");
            var info = new FileInfo(archive);
            var mod = new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "Background mod",
                Status = "AKTYWNY",
                ArchivePath = archive,
                Identity = new ModIdentity
                {
                    RelayModId = modId,
                    GameId = game.Id,
                    OriginalId = "Team-Source",
                    Name = "Background mod",
                    Engine = "GE",
                    Confidence = ModIdentityConfidence.Confirmed,
                    MetadataSource = "fixture",
                    ContentSha256 = "fixture",
                    ArchiveSha256 = "fixture",
                    WorkContentSignature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("missing"))).ToLowerInvariant(),
                    AnalyzedArchiveSize = info.Length,
                    AnalyzedArchiveLastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                    DependencyAnalysis = new ModDependencyAnalysis
                    {
                        Status = ModDependencyAnalysisStatus.Succeeded,
                        Declarations =
                        [
                            new ModDependencyDeclaration
                            {
                                Kind = ModDependencyKind.Required,
                                TargetKind = ModDependencyTargetKind.Mod,
                                TargetModId = "Team-Missing",
                                RawDeclaration = "Team-Missing",
                                Source = "manifest.json#/dependencies/0",
                                Confidence = ModIdentityConfidence.Confirmed
                            }
                        ]
                    }
                }
            };
            await repository.UpsertAsync(mod);
            var operations = new GameOperationState();
            var running = new NotRunningDetector();
            var service = CreateService(paths, operations, running);
            var found = await service.RefreshBackgroundAsync();
            Assert.Contains(found, item => item.IsActive && item.Result!.Status == ModDependencyCheckStatus.Missing
                && item.Result.TargetIdentifier == "Team-Missing");

            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM ModDependencyCheckResults;";
                Assert.Equal(0L, await command.ExecuteScalarAsync());
            }
            Assert.Equal("AKTYWNY", Assert.Single(await repository.GetByGameAsync(game.Id)).Status);

            var resolved = mod with
            {
                Identity = mod.Identity! with
                {
                    DependencyAnalysis = mod.Identity.DependencyAnalysis with
                    {
                        Status = ModDependencyAnalysisStatus.NoDependencies,
                        Declarations = []
                    }
                }
            };
            await repository.UpsertAsync(resolved);
            running.Running = true;
            Assert.True((await service.RefreshBackgroundAsync()).Single().IsActive);
            running.Running = false;
            await using (var shield = new SqliteConnection($"Data Source={paths.ShieldDatabasePath}"))
            {
                await shield.OpenAsync();
                await using var command = shield.CreateCommand();
                command.CommandText = "CREATE TABLE SafeScanSessions (GameId TEXT, State TEXT); INSERT INTO SafeScanSessions VALUES ($game, 'RECOVERY_REQUIRED');";
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                await command.ExecuteNonQueryAsync();
                Assert.True((await service.RefreshBackgroundAsync()).Single().IsActive);
                command.CommandText = "DELETE FROM SafeScanSessions;";
                await command.ExecuteNonQueryAsync();
            }
            using (operations.BeginOperation(game.Id))
                Assert.True((await service.RefreshBackgroundAsync()).Single().IsActive);
            Assert.False((await service.RefreshBackgroundAsync()).Single().IsActive);
            running.Fail = true;
            await Assert.ThrowsAsync<AggregateException>(() => service.RefreshBackgroundAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static DependencyNotificationService CreateService(
        AppDataPaths paths, GameOperationState? operations = null, NotRunningDetector? runningDetector = null)
    {
        var gameRepository = new SqliteGameRepository(paths);
        var modRepository = new SqliteModRepository(paths);
        var library = new ModLibraryService(paths);
        var running = runningDetector ?? new NotRunningDetector();
        return new DependencyNotificationService(
            paths, gameRepository, modRepository, library,
            new ModDependencyCheckService(paths, new ModDependencyGraphService(modRepository)),
            new SafeScanService(paths, modRepository, library, new RelayShieldService(paths), runningGameDetector: running),
            running, operations ?? new GameOperationState(), new FileOperationLogger(paths));
    }

    private static Mod WithAnalysis(Mod mod, ModDependencyAnalysisStatus status)
    {
        var modId = mod.Id == Guid.Empty ? Guid.NewGuid() : mod.Id;
        var gameId = mod.GameId;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{modId:D}:{mod.Name}")))
            .ToLowerInvariant();
        return mod with
        {
            Id = modId,
            Identity = new ModIdentity
            {
                RelayModId = modId,
                GameId = gameId,
                ContentSha256 = hash,
                ArchiveSha256 = hash,
                WorkContentSignature = $"signature-{modId:D}",
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow,
                Confidence = ModIdentityConfidence.Confirmed,
                DependencyAnalysis = new ModDependencyAnalysis { Status = status }
            }
        };
    }

    private static async Task<string> SnapshotAsync(AppDataPaths paths, Game game, IReadOnlyList<Mod> mods)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await ModDependencyCheckService.CaptureSnapshotAsync(connection, transaction, game, mods, default);
    }

    private static ModDependencyCheckRecord Record(
        Game game, Mod mod, IReadOnlyList<ModDependencyCheckResult> results, string snapshot) =>
        new() { GameId = game.Id, SourceModId = mod.Id, CheckedAt = DateTimeOffset.UtcNow, Snapshot = snapshot, Results = results };

    private static ModDependencyCheckResult Result(
        Game game, Mod mod, string? target, ModDependencyCheckStatus status,
        ModDependencyKind kind = ModDependencyKind.Required,
        ModDependencyTargetKind targetKind = ModDependencyTargetKind.Mod,
        bool problem = true, int depth = 0) =>
        new()
        {
            GameId = game.Id,
            RootModId = mod.Id,
            DeclaringModId = mod.Id,
            Status = status,
            Kind = kind,
            TargetKind = targetKind,
            TargetIdentifier = target,
            RequiredVersion = "1.2.3",
            RawDeclaration = target ?? string.Empty,
            Source = "manifest.json#/dependencies/0",
            Confidence = ModIdentityConfidence.Confirmed,
            AnalysisStatus = ModDependencyAnalysisStatus.Succeeded,
            Depth = depth,
            Reason = "Fixture issue",
            IsProblem = problem
        };

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"Relay.DependencyNotifications.{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed class NotRunningDetector : IRunningGameDetector
    {
        public bool Running { get; set; }
        public bool Fail { get; set; }

        public Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default) =>
            Fail ? throw new IOException("Fixture failure") : Task.FromResult(Running);
    }
}
