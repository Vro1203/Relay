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
    public async Task ConfirmedWrongGameSuppressesDependencyNotificationsWithoutResolvingThem()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            var mod = WithAnalysis(new Mod { GameId = game.Id, Name = "Source", Status = "AKTYWNY" },
                ModDependencyAnalysisStatus.Succeeded);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            await new SqliteModRepository(paths).UpsertAsync(mod);
            var snapshot = await SnapshotAsync(paths, game, [mod]);
            var records = new[] { Record(game, mod,
                [Result(game, mod, "Team-Missing", ModDependencyCheckStatus.Missing)], snapshot) };
            var evidence = new TestMismatchEvidence();
            var service = CreateService(paths, evidence: evidence);
            var original = Assert.Single(await service.SynchronizeAsync(game, [mod], records));
            evidence.Message = "Inna gra";

            Assert.Empty(await service.GetAllAsync());
            Assert.Empty(await service.SynchronizeAsync(game, [mod], records));
            evidence.Message = null;
            var restored = Assert.Single(await service.GetAllAsync());
            Assert.Equal(original.Id, restored.Id);
            Assert.True(restored.IsActive);
            Assert.Equal(ModDependencyCheckStatus.Missing, restored.Result!.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BlockedInactiveModPublishesPendingThenEnrichesSameNotificationAndResolvesOnFreshCheck()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            var mod = WithAnalysis(new Mod { GameId = game.Id, Name = "Inactive", Status = "WYŁĄCZONY" },
                ModDependencyAnalysisStatus.Succeeded);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            await new SqliteModRepository(paths).UpsertAsync(mod);
            var snapshot = await SnapshotAsync(paths, game, [mod]);
            var missing = new[]
            {
                Result(game, mod, "Team-One", ModDependencyCheckStatus.Missing),
                Result(game, mod, "Team-Two", ModDependencyCheckStatus.Missing)
            };
            var records = new[] { Record(game, mod, missing, snapshot) };
            var finder = new RecordingFinder { Release = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var service = CreateService(paths, finder: finder);
            var initial = Assert.Single(await service.SynchronizeAsync(
                game, [mod], records, activationModId: mod.Id, beginLookup: true));
            Assert.True(initial.IsSearchingDependencies);
            Assert.Empty(initial.SmartMatches);
            Assert.Equal(0, finder.Calls);

            var enrichment = service.EnrichAsync(game, [mod], records, activationModId: mod.Id);
            await finder.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(Assert.Single(await service.GetAllAsync()).IsSearchingDependencies);
            finder.Release.SetResult();
            var enriched = Assert.Single(await enrichment);
            Assert.Equal(initial.Id, enriched.Id);
            Assert.Equal(initial.FirstSeenAt, enriched.FirstSeenAt);
            Assert.False(enriched.IsSearchingDependencies);
            Assert.Equal(2, enriched.SmartMatches.Count);
            Assert.Equal(2, finder.Calls);

            var unchanged = Assert.Single(await service.SynchronizeAsync(game, [mod], records));
            Assert.True(unchanged.IsActive);
            Assert.Equal(enriched.SmartMatches, unchanged.SmartMatches);
            Assert.Equal(2, finder.Calls);
            finder.Diagnostic = "Revalidated";
            unchanged = Assert.Single(await service.EnrichAsync(game, [mod], records));
            Assert.All(unchanged.SmartMatches, match => Assert.Equal("Revalidated", match.Diagnostic));
            Assert.True(await service.AcknowledgeAsync(unchanged.Id, unchanged.UpdatedAt));
            var unchangedCheck = Assert.Single(await service.SynchronizeAsync(game, [mod], records, beginLookup: true));
            Assert.True(unchangedCheck.IsRead);
            Assert.Equal(unchanged.UpdatedAt, unchangedCheck.UpdatedAt);

            var pendingAgain = Assert.Single(await service.SynchronizeAsync(
                game, [mod], records, activationModId: mod.Id, beginLookup: true));
            Assert.True(pendingAgain.IsSearchingDependencies);
            Assert.False(pendingAgain.IsRead);
            Assert.True(pendingAgain.UpdatedAt > unchanged.UpdatedAt);
            var changed = Assert.Single(await service.SynchronizeAsync(game, [mod],
                [Record(game, mod, [missing[0], missing[1] with { RequiredVersion = "9.0.0" }], snapshot)]));
            Assert.Equal(initial.Id, changed.Id);
            Assert.Empty(changed.SmartMatches);
            var resolved = Assert.Single(await service.SynchronizeAsync(game, [mod],
                [Record(game, mod, [], snapshot)]));
            Assert.False(resolved.IsActive);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await new SqliteModRepository(paths).GetByGameAsync(game.Id)).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EnrichmentReportsIoFailureAndRejectsChangedSnapshotWithoutLeavingPendingState()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root };
            var mod = WithAnalysis(new Mod { GameId = game.Id, Name = "Source", Status = "AKTYWNY" },
                ModDependencyAnalysisStatus.Succeeded);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);
            var snapshot = await SnapshotAsync(paths, game, [mod]);
            var records = new[] { Record(game, mod, [Result(game, mod, "Team-Missing", ModDependencyCheckStatus.Missing)], snapshot) };
            var finder = new RecordingFinder { Fail = true };
            var service = CreateService(paths, finder: finder);
            await service.SynchronizeAsync(game, [mod], records, beginLookup: true);
            var failed = Assert.Single(await service.EnrichAsync(game, [mod], records));
            Assert.False(failed.IsSearchingDependencies);
            Assert.Equal("Fixture offline", Assert.Single(failed.SmartMatches).Diagnostic);
            Assert.Equal(SmartDependencyRecognitionStatus.LookupFailed, failed.SmartMatches[0].RecognitionStatus);

            finder.Fail = false;
            finder.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await service.SynchronizeAsync(game, [mod], records, beginLookup: true);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            Assert.False(Assert.Single(await service.GetAllAsync()).IsSearchingDependencies);
            await service.SynchronizeAsync(game, [mod], records, beginLookup: true);
            var enrichment = service.EnrichAsync(game, [mod], records);
            await repository.UpsertAsync(mod with { Name = "Changed while searching" });
            finder.Release.SetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => enrichment);
            Assert.False(Assert.Single(await service.GetAllAsync()).IsSearchingDependencies);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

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
            Assert.Single(notifications);
            Assert.Equal(DependencyNotificationSeverity.High, notifications[0].Severity);
            Assert.DoesNotContain(notifications, item => item.ModId == disabled.Id);
            var target = notifications[0];
            Assert.True(await service.AcknowledgeAsync(target.Id, target.UpdatedAt));
            var reopened = CreateService(paths);
            target = (await reopened.GetAllAsync()).Single(item => item.Id == target.Id);
            Assert.True(target.IsRead);
            Assert.True(target.IsActive);
            var unchanged = await reopened.SynchronizeAsync(game, [mod, disabled], records);
            Assert.Single(unchanged);
            Assert.True(unchanged.Single(item => item.Id == target.Id).IsRead);

            var changed = results[0] with { Status = ModDependencyCheckStatus.Disabled, Reason = "Dependency disabled." };
            var changedResults = results.ToArray();
            changedResults[0] = changed;
            var changedRecords = new[] { Record(game, mod, changedResults, snapshot), Record(game, disabled, [], snapshot) };
            var updated = await reopened.SynchronizeAsync(game, [mod, disabled], changedRecords);
            var changedNotification = updated.Single(item => item.Id == target.Id);
            Assert.True(changedNotification.IsActive);
            Assert.Equal(ModDependencyCheckStatus.Disabled, changedNotification.Result!.Status);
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
            var finder = new RecordingFinder();
            var service = CreateService(paths, operations, running, finder);
            var found = await service.RefreshBackgroundAsync();
            Assert.Equal(0, finder.Calls);
            Assert.Empty(found.Issues);
            Assert.Contains(found.Notifications, item => item.IsActive && item.Result!.Status == ModDependencyCheckStatus.Missing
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
            Assert.True((await service.RefreshBackgroundAsync()).Notifications.Single().IsActive);
            running.Running = false;
            await using (var shield = new SqliteConnection($"Data Source={paths.ShieldDatabasePath}"))
            {
                await shield.OpenAsync();
                await using var command = shield.CreateCommand();
                command.CommandText = "CREATE TABLE SafeScanSessions (GameId TEXT, State TEXT); INSERT INTO SafeScanSessions VALUES ($game, 'RECOVERY_REQUIRED');";
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                await command.ExecuteNonQueryAsync();
                Assert.True((await service.RefreshBackgroundAsync()).Notifications.Single().IsActive);
                command.CommandText = "DELETE FROM SafeScanSessions;";
                await command.ExecuteNonQueryAsync();
            }
            using (operations.BeginOperation(game.Id))
                Assert.True((await service.RefreshBackgroundAsync()).Notifications.Single().IsActive);
            Assert.False((await service.RefreshBackgroundAsync()).Notifications.Single().IsActive);
            running.Fail = true;
            var failure = Assert.Single((await service.RefreshBackgroundAsync()).Issues);
            Assert.Equal(game.Id, failure.GameId);
            Assert.Contains("IOException: Fixture failure", failure.Description);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SupersededEnrichmentCannotClearOrOverwriteNewerSearch(bool cancelOld)
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Lookup generations", InstallPath = root };
            var mod = WithAnalysis(new Mod { GameId = game.Id, Name = "Source", Status = "AKTYWNY" },
                ModDependencyAnalysisStatus.Succeeded);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            await new SqliteModRepository(paths).UpsertAsync(mod);
            var records = new[] { Record(game, mod, [Result(game, mod, "Team-Missing", ModDependencyCheckStatus.Missing)],
                await SnapshotAsync(paths, game, [mod])) };
            var oldFinder = new RecordingFinder
            {
                Release = new(TaskCreationOptions.RunContinuationsAsynchronously), Diagnostic = "Older result"
            };
            var newFinder = new RecordingFinder
            {
                Release = new(TaskCreationOptions.RunContinuationsAsynchronously), Diagnostic = "Newer result"
            };
            var oldService = CreateService(paths, finder: oldFinder);
            var newService = CreateService(paths, finder: newFinder);
            var initial = Assert.Single(await oldService.SynchronizeAsync(game, [mod], records, beginLookup: true));
            using var cancellation = new CancellationTokenSource();
            var oldTask = oldService.EnrichAsync(game, [mod], records, cancellation.Token);
            await oldFinder.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var newer = Assert.Single(await newService.SynchronizeAsync(game, [mod], records, beginLookup: true));
            Assert.NotEqual(initial.LookupId, newer.LookupId);
            var newTask = newService.EnrichAsync(game, [mod], records);
            await newFinder.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (cancelOld)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldTask);
                Assert.True(Assert.Single(await newService.GetAllAsync()).IsSearchingDependencies);
            }
            newFinder.Release.SetResult();
            var completed = Assert.Single(await newTask);
            if (!cancelOld)
            {
                oldFinder.Release.SetResult();
                await oldTask;
            }
            var saved = Assert.Single(await newService.GetAllAsync());
            Assert.Equal(initial.Id, saved.Id);
            Assert.Equal(completed.LookupId, saved.LookupId);
            Assert.False(saved.IsSearchingDependencies);
            Assert.Equal("Newer result", Assert.Single(saved.SmartMatches).Diagnostic);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Background_StaleSavedSortPreservesFindingsWithoutFailingOrPersistingSort()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Legacy SORT", InstallPath = root, EngineName = "Unreal Engine" };
            var mod = WithAnalysis(new Mod { GameId = game.Id, Name = "Unanalyzed", Status = "AKTYWNY" },
                ModDependencyAnalysisStatus.NotAnalyzed);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mods = new SqliteModRepository(paths);
            await mods.UpsertAsync(mod);
            var orders = new SqliteModLoadOrderRepository(paths);
            var record = new ModLoadOrderRecord
            {
                GameId = game.Id, Engine = "UE", Status = ModLoadOrderStatus.Invalid,
                Snapshot = await SnapshotAsync(paths, game, [mod]), EvaluatedAt = DateTimeOffset.UtcNow,
                EvaluationVersion = ModLoadOrderRecord.CurrentEvaluationVersion,
                Issues = [new ModLoadOrderIssue
                {
                    Id = "preserved", Kind = ModLoadOrderIssueKind.InvalidOrder, ModIds = [mod.Id],
                    Reason = "Existing confirmed order finding", Action = "Manual CHECK"
                }]
            };
            await orders.SaveAsync(game, [mod], record);
            var service = CreateService(paths, loadOrders: new ModLoadOrderService(
                paths, mods, new ModDependencyGraphService(mods), orders));
            var original = Assert.Single(await service.SynchronizeLoadOrderAsync(game, [mod]));
            Assert.True(await service.AcknowledgeAsync(original.Id, original.UpdatedAt));
            var legacyJson = JsonSerializer.Serialize(record with
            {
                Snapshot = "legacy-pre-hotfix-snapshot", Status = ModLoadOrderStatus.NotRequired, Issues = []
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE ModLoadOrderResults SET ResultJson = $json WHERE GameId = $game;";
                command.Parameters.AddWithValue("$json", legacyJson);
                command.Parameters.AddWithValue("$game", game.Id.ToString("D"));
                await command.ExecuteNonQueryAsync();
            }
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var result = await service.RefreshBackgroundAsync();
                Assert.Empty(result.Issues);
                var saved = Assert.Single(result.Notifications);
                Assert.Equal(original.Id, saved.Id);
                Assert.True(saved.IsActive);
                Assert.True(saved.IsRead);
            }
            Assert.Equal("legacy-pre-hotfix-snapshot", (await orders.GetAsync(game.Id))!.Snapshot);
            Assert.Contains("saved evidence is stale", await File.ReadAllTextAsync(paths.LogPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Background_AnalyzerFailureIsPerGameAndUserOperationCancelsOnlyItsVerification()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var firstPath = Path.Combine(root, "first");
            var secondPath = Path.Combine(root, "second");
            Directory.CreateDirectory(firstPath);
            Directory.CreateDirectory(secondPath);
            var first = new Game { Name = "Failing analyzer", InstallPath = firstPath };
            var second = new Game { Name = "Other game", InstallPath = secondPath };
            await games.UpsertAsync(first);
            await games.UpsertAsync(second);
            var checks = new ControlledChecks(first.Id,
                new ModDependencyCheckService(paths, new ModDependencyGraphService(new SqliteModRepository(paths))));
            var operations = new GameOperationState();
            var service = CreateService(paths, operations, checks: checks);
            var failed = await service.RefreshBackgroundAsync();
            var issue = Assert.Single(failed.Issues);
            Assert.Equal(first.Id, issue.GameId);
            Assert.Contains("InvalidDataException: Analyzer fixture failure", issue.Description);
            Assert.Contains(second.Id, checks.Visited);
            Assert.False(operations.IsOperationInProgress(first.Id));
            checks.Block = true;
            checks.Visited.Clear();
            var background = service.RefreshBackgroundAsync();
            await checks.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain(second.Id, checks.Visited);
            var overlapping = await service.RefreshBackgroundAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(overlapping.Issues);
            Assert.Contains(second.Id, checks.Visited);
            Assert.True(operations.TryBeginOperation(first.Id, out var manual));
            using (manual)
            {
                var yielded = await background.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Empty(yielded.Issues);
                Assert.True(operations.IsOperationInProgress(first.Id));
                Assert.False(operations.TryBeginOperation(first.Id, out _));
                Assert.Contains(second.Id, checks.Visited);
            }
            checks.FailingGame = Guid.Empty;
            Assert.Empty((await service.RefreshBackgroundAsync()).Issues);
            Assert.True(operations.TryBeginOperation(first.Id, out var afterFailure));
            afterFailure!.Dispose();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Background_LateUserPreemptionDiscardsAlreadyCalculatedCompatibility()
    {
        var root = CreateRoot();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Late preemption", InstallPath = root };
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(game);
            var mods = new SqliteModRepository(paths);
            var library = new ModLibraryService(paths);
            var operations = new GameOperationState();
            var backups = new PreemptingBackups(operations);
            var running = new NotRunningDetector();
            var verifier = new BackgroundVerificationService(
                games, mods, library, backups,
                new SafeScanService(
                    paths, mods, library, new RelayShieldService(paths),
                    runningGameDetector: running, gameOperations: operations),
                running, operations, new FileOperationLogger(paths),
                new ModDependencyCheckService(paths, new ModDependencyGraphService(mods)),
                new ModLoadOrderService(paths, mods, new ModDependencyGraphService(mods), new SqliteModLoadOrderRepository(paths)),
                new ModCompatibilityService(new SqliteModCompatibilityRepository(paths)));

            var result = await verifier.VerifyAsync();
            Assert.True(backups.Called);
            Assert.Empty(result.CompatibilityResults);
            Assert.Empty(result.Issues);
            Assert.False(operations.IsOperationInProgress(game.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class PreemptingBackups(GameOperationState operations) : IGameBackupService
    {
        public bool Called { get; private set; }
        public Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyAsync(
            Game game, IReadOnlyCollection<string> requiredOriginalPaths, CancellationToken cancellationToken = default)
        {
            Called = true;
            using var userOperation = operations.BeginOperation(game.Id);
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The background verification should have been cancelled.");
        }

        public Task EnsureGameFolderAsync(Game game, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string> BackupOriginalFileAsync(Game game, string originalPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<GameBackupFile?> GetVerifiedOriginalBackupAsync(Guid gameId, string originalPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ControlledChecks(Guid failingGame, IModDependencyCheckService inner) : IModDependencyCheckService
    {
        public Guid FailingGame { get; set; } = failingGame;
        public bool Block { get; set; }
        public HashSet<Guid> Visited { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluateAsync(
            Game game, IReadOnlyList<Mod> mods, ModDeploymentVerificationResult deploymentState,
            IReadOnlySet<Guid>? staleIdentityModIds = null, CancellationToken cancellationToken = default)
        {
            Visited.Add(game.Id);
            if (game.Id == FailingGame)
            {
                if (!Block)
                    throw new InvalidDataException("Analyzer fixture failure");
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return await inner.EvaluateAsync(game, mods, deploymentState, staleIdentityModIds, cancellationToken);
        }

        public Task<IReadOnlyList<ModDependencyCheckRecord>> CheckAsync(
            Game game, IReadOnlyList<Mod> mods, ModDeploymentVerificationResult deploymentState,
            IReadOnlySet<Guid>? staleIdentityModIds = null, CancellationToken cancellationToken = default,
            IProgress<ModDependencyCheckProgress>? progress = null) =>
            inner.CheckAsync(game, mods, deploymentState, staleIdentityModIds, cancellationToken, progress);

        public Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluatePlannedAsync(
            Game game, IReadOnlyList<Mod> persistedMods, IReadOnlyList<Mod> plannedMods,
            IReadOnlySet<Guid>? staleIdentityModIds = null, CancellationToken cancellationToken = default) =>
            inner.EvaluatePlannedAsync(game, persistedMods, plannedMods, staleIdentityModIds, cancellationToken);

        public Task<IReadOnlyList<ModDependencyCheckRecord>> GetResultsAsync(
            Guid gameId, CancellationToken cancellationToken = default) => inner.GetResultsAsync(gameId, cancellationToken);
    }

    private static DependencyNotificationService CreateService(
        AppDataPaths paths, GameOperationState? operations = null, NotRunningDetector? runningDetector = null,
        ISmartDependencyFinder? finder = null, IModLoadOrderService? loadOrders = null,
        IModDependencyCheckService? checks = null, IGameMismatchEvidence? evidence = null)
    {
        var gameRepository = new SqliteGameRepository(paths);
        var modRepository = new SqliteModRepository(paths);
        var library = new ModLibraryService(paths);
        var running = runningDetector ?? new NotRunningDetector();
        var operationState = operations ?? new GameOperationState();
        return new DependencyNotificationService(
            paths, gameRepository, modRepository, library,
            checks ?? new ModDependencyCheckService(paths, new ModDependencyGraphService(modRepository)),
            new SafeScanService(
                paths, modRepository, library, new RelayShieldService(paths),
                runningGameDetector: running, gameOperations: operationState),
            running, operationState, new FileOperationLogger(paths),
            loadOrders: loadOrders, smartDependencies: finder, gameMismatchEvidence: evidence);
    }

    private sealed class TestMismatchEvidence : IGameMismatchEvidence
    {
        public string? Message { get; set; }
        public Task<string?> GetCachedMismatchAsync(Game game, Mod mod, CancellationToken cancellationToken = default) =>
            Task.FromResult(Message);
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

    private sealed class RecordingFinder : ISmartDependencyFinder
    {
        public int Calls { get; private set; }
        public bool Fail { get; set; }
        public string? Diagnostic { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Release { get; set; }

        public async Task<IReadOnlyList<SmartDependencyMatch>> FindAsync(
            ModDependencyCheckResult result, string? gameName, CancellationToken cancellationToken = default)
        {
            Calls++;
            Started.TrySetResult();
            if (Release is not null)
                await Release.Task.WaitAsync(cancellationToken);
            if (Fail)
                throw new IOException("Fixture offline");
            return [new SmartDependencyMatch
            {
                Name = result.TargetIdentifier!,
                Platform = ConnectPlatform.Thunderstore,
                RequiredVersion = result.RequiredVersion,
                Diagnostic = Diagnostic,
                RecognitionStatus = SmartDependencyRecognitionStatus.SourceUnavailable
            }];
        }
    }

    private sealed class NotRunningDetector : IRunningGameDetector
    {
        public bool Running { get; set; }
        public bool Fail { get; set; }

        public Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default) =>
            Fail ? throw new IOException("Fixture failure") : Task.FromResult(Running);
    }
}
