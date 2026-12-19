using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Relay.Tests.Infrastructure;

public sealed class ModConflictTests
{
    private readonly ITestOutputHelper _output;

    public ModConflictTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task ConflictCore_DoesNotTreatMismatchedActiveDeploymentsAsShared()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game") };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateMod(game.Id, "A", "AKTYWNY");
            var second = CreateMod(game.Id, "B", "AKTYWNY");
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);
            var destination = Path.Combine(game.InstallPath, "shared.dat");
            await InsertDeploymentAsync(paths, game.Id, first.Id,
                Path.Combine(root, "a.dat"), destination, RepeatHex("1"));
            await InsertDeploymentAsync(paths, game.Id, second.Id,
                Path.Combine(root, "b.dat"), destination, RepeatHex("2"));

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            var edge = Assert.Single(snapshot.Edges, item => item.ProblemPaths.Contains(destination));

            Assert.Equal(ModConflictState.Unknown, edge.State);
            Assert.NotEqual(ModConflictConfidence.High, edge.Confidence);
            Assert.Equal(2, snapshot.Files.Count);
            Assert.All(snapshot.Files, entry => Assert.NotNull(entry.Sha256));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCore_SharedDeploymentBecomesUnknownAfterExternalChange()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game") };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateMod(game.Id, "A", "AKTYWNY");
            var second = CreateMod(game.Id, "B", "AKTYWNY");
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);
            var destination = Path.Combine(game.InstallPath, "shared.dat");
            await InsertDeploymentAsync(paths, game.Id, first.Id,
                Path.Combine(root, "a.dat"), destination, RepeatHex("1"));
            await InsertDeploymentAsync(paths, game.Id, second.Id,
                Path.Combine(root, "b.dat"), destination, RepeatHex("1"));
            var service = new ModConflictService(paths);

            var initial = await service.RefreshAsync(game.Id);
            Assert.Equal(ModConflictState.SharedFile,
                Assert.Single(initial.Edges, item => item.ProblemPaths.Contains(destination)).State);
            await using (var writer = File.Open(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                var locked = await service.RefreshAsync(game.Id);
                Assert.Equal(ModConflictState.Unknown,
                    Assert.Single(locked.Edges, item => item.ProblemPaths.Contains(destination)).State);
            }
            var timestamp = File.GetLastWriteTimeUtc(destination);
            await File.WriteAllBytesAsync(destination, Enumerable.Repeat((byte)'2', 16).ToArray());
            File.SetLastWriteTimeUtc(destination, timestamp);

            var changed = await service.RefreshAsync(game.Id);
            Assert.Equal(ModConflictState.Unknown,
                Assert.Single(changed.Edges, item => item.ProblemPaths.Contains(destination)).State);
            var saved = await service.GetSnapshotAsync(game.Id);
            Assert.Equal(ModConflictState.Unknown,
                Assert.Single(saved.Edges, item => item.ProblemPaths.Contains(destination)).State);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCore_RehashesExternalDeploymentChanges()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "External change fixture",
                InstallPath = Path.Combine(root, "game")
            };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(game.Id, "External mod", "AKTYWNY");
            await repository.UpsertAsync(mod);

            var destination = Path.Combine(game.InstallPath, "shared.dat");
            await File.WriteAllTextAsync(destination, "first");
            await InsertDeploymentAsync(
                paths,
                game.Id,
                mod.Id,
                Path.Combine(root, "source.dat"),
                destination,
                RepeatHex("1"));
            var service = new ModConflictService(paths);
            var initial = await service.RefreshAsync(game.Id);
            var initialHash = Assert.Single(initial.Files).Sha256;

            await File.WriteAllTextAsync(destination, "changed outside Relay");
            var changed = await service.RefreshAsync(game.Id);
            var changedHash = Assert.Single(changed.Files).Sha256;

            Assert.NotEqual(initialHash, changedHash);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCheck_NoConfirmedConflictDoesNotRecommendOrBlock()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Resolution fixture",
                InstallPath = Path.Combine(root, "game")
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(game.Id, "No conflict", "AKTYWNY");
            await repository.UpsertAsync(mod);

            var conflictService = new ModConflictService(paths);
            var library = new ModLibraryService(paths);
            var checkService = new ModConflictCheckService(
                paths,
                repository,
                library,
                conflictService);
            var mods = await repository.GetByGameAsync(game.Id);
            var record = await checkService.CheckAsync(game, mods);
            Assert.Equal(ModConflictCheckStatus.Clean, record.Status);
            Assert.Empty(record.Findings);

            var plan = await checkService.CreateResolutionPlanAsync(game, mods);
            Assert.Equal(Guid.Empty, plan.KeepModId);
            Assert.False(plan.RequiresUserConfirmation);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCheck_PreviewReturnsFreshFindingsWithoutPersistingIndexOrEdges()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Preview fixture", InstallPath = Path.Combine(root, "game") };
            Directory.CreateDirectory(game.InstallPath);
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateMod(game.Id, "A", "AKTYWNY");
            var second = CreateMod(game.Id, "B", "AKTYWNY");
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);
            var destination = Path.Combine(game.InstallPath, "shared.dat");
            await InsertDeploymentAsync(paths, game.Id, first.Id,
                Path.Combine(root, "a.dat"), destination, RepeatHex("1"));
            await InsertDeploymentAsync(paths, game.Id, second.Id,
                Path.Combine(root, "b.dat"), destination, RepeatHex("1"));
            var conflicts = new ModConflictService(paths);
            var before = await conflicts.RefreshAsync(game.Id);
            Assert.Equal(ModConflictState.SharedFile, Assert.Single(before.Edges).State);
            var check = new ModConflictCheckService(paths, repository, new ModLibraryService(paths), conflicts);
            var changedActivity = await check.CheckCurrentContentWithoutPersistingAsync(
                game, [first, second with { Status = "WYŁĄCZONY" }]);
            Assert.Contains(changedActivity.Findings, finding => finding.State == ModConflictState.Unknown);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                check.CheckCurrentContentWithoutPersistingAsync(game, [first]));
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before),
                System.Text.Json.JsonSerializer.Serialize(await conflicts.GetSnapshotAsync(game.Id)));
            var timestamp = File.GetLastWriteTimeUtc(destination);
            await File.WriteAllBytesAsync(destination, Enumerable.Repeat((byte)'2', 16).ToArray());
            File.SetLastWriteTimeUtc(destination, timestamp);

            var preview = await check.CheckCurrentContentWithoutPersistingAsync(game, [first, second]);
            Assert.Contains(preview.Findings, finding =>
                finding.State == ModConflictState.Unknown
                && finding.ModIds.Contains(first.Id)
                && finding.ModIds.Contains(second.Id));
            var after = await conflicts.GetSnapshotAsync(game.Id);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before),
                System.Text.Json.JsonSerializer.Serialize(after));

            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER FailConflictPreview BEFORE INSERT ON ModFileIndex
                    BEGIN SELECT RAISE(ABORT, 'fixture preview failure'); END;
                    """;
                await command.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAsync<SqliteException>(() =>
                check.CheckCurrentContentWithoutPersistingAsync(game, [first, second]));
            var afterFailure = await conflicts.GetSnapshotAsync(game.Id);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before),
                System.Text.Json.JsonSerializer.Serialize(afterFailure));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCheck_PreviewDoesNotConfirmEdgesWhoseActivityWasProjected()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Projected BAG", InstallPath = Path.Combine(root, "game") };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var source = CreateMod(game.Id, "Source", "AKTYWNY");
            source = source with
            {
                Identity = source.Identity! with
                {
                    DependencyAnalysis = new ModDependencyAnalysis
                    {
                        Status = ModDependencyAnalysisStatus.Succeeded,
                        Declarations =
                        [
                            new ModDependencyDeclaration
                            {
                                Kind = ModDependencyKind.Incompatible, RawDeclaration = "Target",
                                TargetModId = "Target", TargetName = "Target",
                                Source = "fixture", Confidence = ModIdentityConfidence.Confirmed
                            }
                        ]
                    }
                }
            };
            var target = CreateMod(game.Id, "Target", "WYŁĄCZONY");
            var unrelated = CreateMod(game.Id, "Other", "AKTYWNY");
            await repository.UpsertAsync(source);
            await repository.UpsertAsync(target);
            await repository.UpsertAsync(unrelated);
            var conflicts = new ModConflictService(paths);
            var check = new ModConflictCheckService(paths, repository, new ModLibraryService(paths), conflicts);
            var saved = await conflicts.RefreshAsync(game.Id);

            var projected = await check.CheckCurrentContentWithoutPersistingAsync(
                game, [source, target with { Status = "AKTYWNY" }, unrelated]);
            Assert.Equal(ModConflictCheckStatus.Potential, projected.Status);
            Assert.Contains(projected.Findings, finding =>
                finding.State == ModConflictState.Unknown
                && !finding.IsActiveConflict
                && finding.ModIds.Contains(source.Id)
                && finding.ModIds.Contains(target.Id));
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(saved),
                System.Text.Json.JsonSerializer.Serialize(await conflicts.GetSnapshotAsync(game.Id)));

            target = target with { Status = "AKTYWNY" };
            await repository.UpsertAsync(target);
            var unrelatedChange = await check.CheckCurrentContentWithoutPersistingAsync(
                game, [source, target, unrelated with { Status = "WYŁĄCZONY" }]);
            Assert.Equal(ModConflictCheckStatus.Confirmed, unrelatedChange.Status);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictResolution_DoesNotAssumeNoDependentsWhenGraphIsUnavailable(bool graphFails)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game") };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateMod(game.Id, "A", "AKTYWNY");
            var second = CreateMod(game.Id, "B", "AKTYWNY");
            var edge = new ModConflictEdge
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                ModIds = [first.Id, second.Id],
                State = ModConflictState.FileConflict,
                Status = ModConflictState.FileConflict,
                Reason = "Fixture",
                Severity = ModConflictSeverity.Major,
                Confidence = ModConflictConfidence.High,
                Source = "Fixture",
                Scope = ModConflictScope.Current
            };
            var snapshot = new ModConflictSnapshot { GameId = game.Id, Edges = [edge] };
            var service = new ModConflictCheckService(
                paths, repository, new ModLibraryService(paths), new FixedConflictService(snapshot),
                graphFails ? new FailingDependencyGraph() : null);

            if (graphFails)
                await Assert.ThrowsAsync<IOException>(() => service.CreateResolutionPlanAsync(game, [first, second]));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateResolutionPlanAsync(game, [first, second]));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictResolution_CountsDependentsByResolvedModIdentifier()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game") };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateMod(game.Id, "A", "AKTYWNY");
            first = first with
            {
                Version = "1.0",
                Identity = first.Identity! with
                {
                    OriginalId = "fixture.alpha", Engine = "GE", Version = "1.0",
                    Confidence = ModIdentityConfidence.Confirmed, MetadataSource = "fixture"
                }
            };
            var second = CreateMod(game.Id, "B", "AKTYWNY");
            second = second with
            {
                Version = "1.0",
                Identity = second.Identity! with
                {
                    OriginalId = "fixture.beta", Engine = "GE", Version = "1.0",
                    Confidence = ModIdentityConfidence.Confirmed, MetadataSource = "fixture"
                }
            };
            var dependent = CreateMod(game.Id, "Dependent", "AKTYWNY");
            dependent = dependent with
            {
                Identity = dependent.Identity! with
                {
                    OriginalId = "fixture.dependent", Engine = "GE",
                    Confidence = ModIdentityConfidence.Confirmed
                }
            };
            var indirect = CreateMod(game.Id, "Indirect", "AKTYWNY");
            var optional = CreateMod(game.Id, "Optional", "AKTYWNY");
            var mods = new[] { first, second, dependent, indirect, optional };
            for (var index = 0; index < mods.Length; index++)
            {
                var directory = Path.Combine(root, mods[index].Id.ToString("N"));
                Directory.CreateDirectory(directory);
                var archive = Path.Combine(directory, "fixture.zip");
                await File.WriteAllTextAsync(archive, "fixture");
                var info = new FileInfo(archive);
                var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(archive))).ToLowerInvariant();
                mods[index] = mods[index] with
                {
                    ArchivePath = archive,
                    Identity = mods[index].Identity! with
                    {
                        ArchiveSha256 = hash,
                        ContentSha256 = hash,
                        AnalyzedArchiveSize = info.Length,
                        AnalyzedArchiveLastWriteUtc = info.LastWriteTimeUtc,
                        WorkContentSignature = Convert.ToHexString(SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes("missing"))).ToLowerInvariant(),
                        DependencyAnalysis = new ModDependencyAnalysis { Status = ModDependencyAnalysisStatus.Succeeded }
                    }
                };
            }
            var declaration = new ModDependencyDeclaration
            {
                Kind = ModDependencyKind.Required,
                TargetKind = ModDependencyTargetKind.Mod,
                TargetModId = "fixture.alpha",
                RawDeclaration = "fixture.alpha",
                Source = "fixture",
                Confidence = ModIdentityConfidence.Confirmed
            };
            var graph = new ModDependencyGraphSnapshot
            {
                GameId = game.Id,
                Mods = mods,
                Sources = mods.Select(mod => new ModDependencyGraphSource
                {
                    GameId = game.Id,
                    SourceModId = mod.Id,
                    ContentSha256 = mod.Identity!.ContentSha256,
                    Status = ModDependencyAnalysisStatus.Succeeded
                }).ToArray(),
                Declarations =
                [
                    new ModDependencyGraphDeclaration
                    {
                        GameId = game.Id, SourceModId = dependent.Id, Declaration = declaration
                    },
                    new ModDependencyGraphDeclaration
                    {
                        GameId = game.Id, SourceModId = indirect.Id,
                        Declaration = declaration with { TargetModId = "fixture.dependent" }
                    },
                    new ModDependencyGraphDeclaration
                    {
                        GameId = game.Id, SourceModId = optional.Id,
                        Declaration = declaration with { Kind = ModDependencyKind.Optional }
                    }
                ]
            };
            var edge = new ModConflictEdge
            {
                Id = Guid.NewGuid(), GameId = game.Id, ModIds = [first.Id, second.Id],
                State = ModConflictState.DeclaredConflict, Status = ModConflictState.DeclaredConflict,
                Reason = "Fixture", Severity = ModConflictSeverity.Major,
                Confidence = ModConflictConfidence.High, Source = "fixture", Scope = ModConflictScope.Current
            };
            var service = new ModConflictCheckService(
                paths, repository, new ModLibraryService(paths),
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new FixedDependencyGraph(graph));

            var plan = await service.CreateResolutionPlanAsync(game, mods);

            Assert.Equal(2, Assert.Single(plan.Recommendations, item => item.ModId == first.Id).DependentActiveModCount);
            Assert.Equal(0, Assert.Single(plan.Recommendations, item => item.ModId == second.Id).DependentActiveModCount);
            Assert.True(Assert.Single(plan.Recommendations, item => item.ModId == first.Id).IsRecommended);

            var unrelatedEdge = edge with { Id = Guid.NewGuid(), ModIds = [dependent.Id, indirect.Id] };
            var separateService = new ModConflictCheckService(
                paths, repository, new ModLibraryService(paths),
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge, unrelatedEdge] }),
                new FixedDependencyGraph(graph));
            var separatePlan = await separateService.CreateResolutionPlanAsync(game, mods);
            Assert.Equal(first.Id, separatePlan.KeepModId);
            Assert.Equal([second.Id], separatePlan.DisableModIds);

            var unrelatedLibrary = new TrackingModLibrary();
            var unrelatedService = new ModConflictCheckService(
                paths, new TrackingModRepository(mods), unrelatedLibrary,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge, unrelatedEdge] }),
                new FixedDependencyGraph(graph));
            var unrelatedResult = await unrelatedService.ApplyResolutionAsync(game, mods, new ModConflictResolutionPlan
            {
                GameId = game.Id, KeepModId = first.Id, DisableModIds = [indirect.Id],
                RequiresUserConfirmation = true
            });
            Assert.False(unrelatedResult.Applied);
            Assert.Empty(unrelatedLibrary.DisableCalls);
            Assert.Contains(unrelatedResult.Errors, error => error.Contains("potwierdzonego konfliktu", StringComparison.Ordinal));

            var unsafePlan = new ModConflictResolutionPlan
            {
                GameId = game.Id,
                KeepModId = second.Id,
                DisableModIds = [first.Id],
                RequiresUserConfirmation = true
            };
            var blocked = await service.ApplyResolutionAsync(game, mods, unsafePlan);
            Assert.False(blocked.Applied);
            Assert.Empty(blocked.DisabledModIds);
            Assert.Contains(blocked.Errors, error => error.Contains("Dependent", StringComparison.Ordinal));
            Assert.Equal("fixture", await File.ReadAllTextAsync(mods[0].ArchivePath!));

            var staleActivity = mods.Select(mod =>
                mod.Id == dependent.Id || mod.Id == indirect.Id
                    ? mod with { Status = "WYŁĄCZONY" }
                    : mod).ToArray();
            var staleActivityLibrary = new TrackingModLibrary();
            var staleActivityService = new ModConflictCheckService(
                paths, new TrackingModRepository(mods), staleActivityLibrary,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new FixedDependencyGraph(graph));
            var staleActivityResult = await staleActivityService.ApplyResolutionAsync(game, staleActivity, unsafePlan);
            Assert.False(staleActivityResult.Applied);
            Assert.Empty(staleActivityLibrary.DisableCalls);
            Assert.Contains(staleActivityResult.Errors, error => error.Contains("zmienił się", StringComparison.Ordinal));

            var trackingRepository = new TrackingModRepository(mods);
            var trackingLibrary = new TrackingModLibrary();
            var applyingService = new ModConflictCheckService(
                paths, trackingRepository, trackingLibrary,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new FixedDependencyGraph(graph));
            var safePlan = new ModConflictResolutionPlan
            {
                GameId = game.Id, KeepModId = first.Id, DisableModIds = [second.Id],
                RequiresUserConfirmation = true
            };
            var applied = await applyingService.ApplyResolutionAsync(game, mods, safePlan);
            Assert.True(applied.Applied);
            Assert.True(applied.Verified);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await trackingRepository.GetByGameAsync(game.Id),
                item => item.Id == second.Id).Status);

            var changingGraph = graph with
            {
                Sources = graph.Sources.Select(source => source.SourceModId == first.Id
                    ? source with { Status = ModDependencyAnalysisStatus.Partial }
                    : source).ToArray()
            };
            var changingLibrary = new TrackingModLibrary();
            var changingService = new ModConflictCheckService(
                paths, new TrackingModRepository(mods), changingLibrary,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new ChangingDependencyGraph(graph, changingGraph));
            var changingResult = await changingService.ApplyResolutionAsync(game, mods, safePlan);
            Assert.False(changingResult.Applied);
            Assert.Empty(changingLibrary.DisableCalls);
            Assert.Contains(changingResult.Errors, error => error.Contains("zmienił się", StringComparison.Ordinal));

            foreach (var uncertainState in new[]
                     {
                         ModConflictState.PotentialConflict,
                         ModConflictState.Unknown,
                         ModConflictState.NotAnalyzed
                     })
            {
                var uncertainEdge = edge with
                {
                    Id = Guid.NewGuid(), ModIds = [first.Id, dependent.Id],
                    State = uncertainState, Status = uncertainState
                };
                var uncertainRepository = new TrackingModRepository(mods);
                var uncertainService = new ModConflictCheckService(
                    paths, uncertainRepository, new TrackingModLibrary(),
                    new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge, uncertainEdge] }),
                    new FixedDependencyGraph(graph));
                var uncertainResult = await uncertainService.ApplyResolutionAsync(game, mods, safePlan);
                Assert.True(uncertainResult.Applied);
                Assert.False(uncertainResult.Verified);
                Assert.Contains(uncertainResult.Errors, error => error.Contains("niepewne", StringComparison.Ordinal));
                var uncertainCheck = await uncertainService.CheckAsync(
                    game, await uncertainRepository.GetByGameAsync(game.Id));
                Assert.Equal(ModConflictCheckStatus.Potential, uncertainCheck.Status);
            }

            Directory.CreateDirectory(game.InstallPath);
            foreach (var mod in mods)
                await repository.UpsertAsync(mod);
            var storedMods = await repository.GetByGameAsync(game.Id);
            var actualGraphLibrary = new TrackingModLibrary();
            var actualGraphService = new ModConflictCheckService(
                paths, repository, actualGraphLibrary,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                repository);
            var actualGraphResult = await actualGraphService.ApplyResolutionAsync(game, storedMods, safePlan);
            Assert.True(actualGraphResult.Applied, string.Join("; ", actualGraphResult.Errors));
            Assert.True(actualGraphResult.Verified);
            Assert.Equal([second.Id], actualGraphLibrary.DisableCalls);
            await repository.UpsertAsync(mods.Single(mod => mod.Id == second.Id));

            var source = Path.Combine(root, "deployment-source.dat");
            var destination = Path.Combine(game.InstallPath, "deployment.dat");
            await File.WriteAllBytesAsync(source, Enumerable.Repeat((byte)'4', 16).ToArray());
            await InsertDeploymentAsync(paths, game.Id, second.Id, source, destination, RepeatHex("4"));
            var realService = new ModConflictCheckService(
                paths, repository,
                new ModLibraryService(paths, gameRepository: new SqliteGameRepository(paths), modRepository: repository),
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new FixedDependencyGraph(graph));
            var realResult = await realService.ApplyResolutionAsync(game, mods, safePlan);
            Assert.True(realResult.Applied, string.Join("; ", realResult.Errors));
            Assert.True(realResult.Verified);
            Assert.False(File.Exists(destination));
            Assert.True(File.Exists(source));
            Assert.True(File.Exists(mods[1].ArchivePath));
            Assert.Equal("WYŁĄCZONY", Assert.Single(await repository.GetByGameAsync(game.Id),
                item => item.Id == second.Id).Status);
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM DeploymentRegistry WHERE ModId = $id;";
                command.Parameters.AddWithValue("$id", second.Id.ToString("D"));
                Assert.Equal(0L, await command.ExecuteScalarAsync());
            }

            var rollbackRepository = new TrackingModRepository(mods);
            var rollbackLibrary = new TrackingModLibrary { FailDisableId = first.Id };
            var rollbackService = new ModConflictCheckService(
                paths, rollbackRepository, rollbackLibrary,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new FixedDependencyGraph(graph));
            var rollbackPlan = new ModConflictResolutionPlan
            {
                GameId = game.Id, KeepModId = second.Id, DisableModIds = [first.Id, dependent.Id, indirect.Id],
                RequiresUserConfirmation = true
            };
            var rolledBack = await rollbackService.ApplyResolutionAsync(game, mods, rollbackPlan);
            Assert.False(rolledBack.Applied);
            Assert.Equal([indirect.Id, dependent.Id, first.Id], rollbackLibrary.DisableCalls);
            Assert.Equal([dependent.Id, indirect.Id], rollbackLibrary.InstallCalls);
            Assert.All((await rollbackRepository.GetByGameAsync(game.Id))
                .Where(item => item.Id == dependent.Id || item.Id == indirect.Id),
                item => Assert.Equal("AKTYWNY", item.Status));

            var failureRepository = new TrackingModRepository(mods);
            var failureLibrary = new TrackingModLibrary { ThrowDisableId = first.Id, FailInstallId = dependent.Id };
            var failureService = new ModConflictCheckService(
                paths, failureRepository, failureLibrary,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new FixedDependencyGraph(graph));
            var failedRollback = await failureService.ApplyResolutionAsync(game, mods, rollbackPlan);
            Assert.False(failedRollback.Applied);
            Assert.Contains(dependent.Id, failedRollback.DisabledModIds);
            Assert.Contains(failedRollback.Errors, error => error.Contains("Dependent", StringComparison.Ordinal));
            Assert.Equal("OSTRZEŻENIE", Assert.Single(await failureRepository.GetByGameAsync(game.Id),
                item => item.Id == first.Id).Status);

            var archivePath = mods[0].ArchivePath!;
            var timestamp = File.GetLastWriteTimeUtc(archivePath);
            await File.WriteAllTextAsync(archivePath, "changed");
            File.SetLastWriteTimeUtc(archivePath, timestamp);
            var stalePlan = await service.CreateResolutionPlanAsync(game, mods);
            Assert.All(stalePlan.Recommendations, item => Assert.False(item.IsRecommended));
            Assert.Equal(Guid.Empty, stalePlan.KeepModId);
            var staleRepository = new TrackingModRepository(mods);
            var staleLibrary = new TrackingModLibrary();
            var staleService = new ModConflictCheckService(
                paths, staleRepository, staleLibrary,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new FixedDependencyGraph(graph));
            var blockedStale = await staleService.ApplyResolutionAsync(game, mods, safePlan);
            Assert.False(blockedStale.Applied);
            Assert.Empty(staleLibrary.DisableCalls);

            await File.WriteAllTextAsync(archivePath, "fixture");
            File.SetLastWriteTimeUtc(archivePath, timestamp);
            var partialGraph = graph with
            {
                Sources = graph.Sources.Select(source => source.SourceModId == dependent.Id
                    ? source with { Status = ModDependencyAnalysisStatus.Partial }
                    : source).ToArray()
            };
            var incompleteService = new ModConflictCheckService(
                paths, repository, new ModLibraryService(paths),
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [edge] }),
                new FixedDependencyGraph(partialGraph));
            var incompletePlan = await incompleteService.CreateResolutionPlanAsync(game, mods);
            Assert.All(incompletePlan.Recommendations, item => Assert.False(item.IsRecommended));

            var potentialEdge = edge with
            {
                State = ModConflictState.PotentialConflict,
                Status = ModConflictState.PotentialConflict
            };
            var potentialService = new ModConflictCheckService(
                paths, repository, new ModLibraryService(paths),
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id, Edges = [potentialEdge] }),
                new FixedDependencyGraph(graph));
            var potentialPlan = await potentialService.CreateResolutionPlanAsync(game, mods);
            Assert.All(potentialPlan.Recommendations, item => Assert.False(item.IsRecommended));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictResolution_RejectsExternalStatusChangeDespiteRepositoryCache()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = Path.Combine(root, "game") };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var first = CreateMod(game.Id, "First", "AKTYWNY");
            var second = CreateMod(game.Id, "Second", "AKTYWNY");
            await repository.UpsertAsync(first);
            await repository.UpsertAsync(second);
            var staleMods = await repository.GetByGameAsync(game.Id);

            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE Mods SET Status = 'WYŁĄCZONY' WHERE Id = $id;";
                command.Parameters.AddWithValue("$id", second.Id.ToString("D"));
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }
            Assert.Equal("AKTYWNY", Assert.Single(
                await repository.GetByGameAsync(game.Id), mod => mod.Id == second.Id).Status);
            var library = new TrackingModLibrary();
            var service = new ModConflictCheckService(
                paths, repository, library,
                new FixedConflictService(new ModConflictSnapshot { GameId = game.Id }),
                repository);
            var result = await service.ApplyResolutionAsync(game, staleMods, new ModConflictResolutionPlan
            {
                GameId = game.Id,
                KeepModId = first.Id,
                DisableModIds = [second.Id],
                RequiresUserConfirmation = true
            });

            Assert.False(result.Applied);
            Assert.False(result.Verified);
            Assert.Empty(library.DisableCalls);
            Assert.Contains(result.Errors, error => error.Contains("zmienił się", StringComparison.Ordinal));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCheck_CurrentContentPreviewDoesNotOverwriteSavedResult()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Preview fixture", InstallPath = Path.Combine(root, "game") };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(game.Id, "Mod", "AKTYWNY");
            await repository.UpsertAsync(mod);
            var checkService = new ModConflictCheckService(
                paths, repository, new ModLibraryService(paths), new ModConflictService(paths));
            var planned = new[] { mod with { Status = "WYŁĄCZONY" } };
            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT ResultJson FROM ModConflictCheckResults WHERE GameId = $gameId;";
            command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));

            await checkService.CheckCurrentContentWithoutPersistingAsync(game, planned);
            Assert.Null(await command.ExecuteScalarAsync());
            var current = await checkService.CheckAsync(game, [mod]);
            var saved = Assert.IsType<string>(await command.ExecuteScalarAsync());

            var preview = await checkService.CheckCurrentContentWithoutPersistingAsync(game, planned);

            Assert.NotEqual(current.Snapshot, preview.Snapshot);
            Assert.Equal(saved, await command.ExecuteScalarAsync());
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(10000)]
    public async Task ConflictCore_PerformanceScalesForEmptyAndLargeLibraries(int modCount)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = $"Large library {modCount}",
                InstallPath = Path.Combine(root, "game")
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            await InsertSyntheticModsAsync(paths, game.Id, modCount);

            using var process = Process.GetCurrentProcess();
            var cpuBefore = process.TotalProcessorTime;
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            stopwatch.Stop();
            var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            var cpuMilliseconds = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            _output.WriteLine(
                "WALKI Refresh: mods={0}; elapsedMs={1:F2}; processCpuMs={2:F2}; allocatedBytes={3}; workingSetBytes={4}",
                modCount,
                stopwatch.Elapsed.TotalMilliseconds,
                cpuMilliseconds,
                allocatedBytes,
                process.WorkingSet64);

            Assert.Empty(snapshot.Files);
            Assert.Empty(snapshot.Edges);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(modCount == 0 ? 5 : 30),
                $"Refresh of {modCount} mods took {stopwatch.Elapsed}.");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCore_DetectsFilesSharedConflictsPotentialAndNamesInOtherDirectories()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "WALKI fixture",
                InstallPath = Path.Combine(root, "game")
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);

            var activeA = CreateMod(game.Id, "A", "AKTYWNY");
            var activeB = CreateMod(game.Id, "B", "AKTYWNY");
            var disabled = CreateMod(game.Id, "Disabled", "WYŁĄCZONY");
            foreach (var mod in new[] { activeA, activeB, disabled })
                await repository.UpsertAsync(mod);

            await InsertDeploymentAsync(
                paths,
                game.Id,
                activeA.Id,
                Path.Combine(root, "a", "same.bin"),
                Path.Combine(root, "game", "plugins", "same.bin"),
                RepeatHex("1"));
            await InsertDeploymentAsync(
                paths,
                game.Id,
                activeB.Id,
                Path.Combine(root, "b", "same.bin"),
                Path.Combine(root, "game", "plugins", "same.bin"),
                RepeatHex("2"));
            await InsertDeploymentAsync(
                paths,
                game.Id,
                activeA.Id,
                Path.Combine(root, "a", "potential.bin"),
                Path.Combine(root, "game", "plugins", "potential.bin"),
                RepeatHex("7"));
            await InsertDeploymentAsync(
                paths,
                game.Id,
                disabled.Id,
                Path.Combine(root, "disabled", "potential.bin"),
                Path.Combine(root, "game", "plugins", "potential.bin"),
                RepeatHex("8"),
                writeDestination: false);
            await InsertDeploymentAsync(
                paths,
                game.Id,
                activeA.Id,
                Path.Combine(root, "a", "shared.dat"),
                Path.Combine(root, "game", "data", "shared.dat"),
                RepeatHex("4"));
            await InsertDeploymentAsync(
                paths,
                game.Id,
                activeB.Id,
                Path.Combine(root, "b", "shared.dat"),
                Path.Combine(root, "game", "data", "shared.dat"),
                RepeatHex("4"));
            await InsertDeploymentAsync(
                paths,
                game.Id,
                activeA.Id,
                Path.Combine(root, "a", "same-name.txt"),
                Path.Combine(root, "game", "content", "same-name.txt"),
                RepeatHex("5"));
            await InsertDeploymentAsync(
                paths,
                game.Id,
                activeB.Id,
                Path.Combine(root, "b", "same-name.txt"),
                Path.Combine(root, "game", "other", "same-name.txt"),
                RepeatHex("6"));

            var service = new ModConflictService(paths);
            var snapshot = await service.RefreshAsync(game.Id);

            Assert.Contains(snapshot.Edges, edge =>
                edge.State == ModConflictState.Unknown
                && edge.ProblemPaths.Any(path => path.EndsWith("same.bin", StringComparison.OrdinalIgnoreCase)));
            Assert.Contains(snapshot.Edges, edge =>
                edge.State == ModConflictState.PotentialConflict
                && edge.Scope == ModConflictScope.Mixed);
            Assert.Contains(snapshot.Edges, edge =>
                edge.State == ModConflictState.SharedFile
                && edge.ModIds.Contains(activeA.Id)
                && edge.ModIds.Contains(activeB.Id));
            Assert.DoesNotContain(snapshot.Edges, edge =>
                edge.ProblemPaths.Any(path => path.EndsWith("same-name.txt", StringComparison.OrdinalIgnoreCase))
                && edge.ModIds.Count == 2
                && edge.ModIds.Contains(activeA.Id)
                && edge.ModIds.Contains(activeB.Id)
                && pathInDifferentDirectory(edge.ProblemPaths));

            var restored = await service.GetSnapshotAsync(game.Id);
            Assert.Equal(snapshot.Edges.Count, restored.Edges.Count);
            Assert.Equal(snapshot.Files.Count, restored.Files.Count);

            await repository.DeleteAsync(disabled.Id);
            var afterRemove = await service.GetSnapshotAsync(game.Id);
            Assert.DoesNotContain(afterRemove.Edges, edge => edge.ModIds.Contains(disabled.Id));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCore_RejectsArchivePathTraversalAndIndexesLargeFilesConservatively()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Traversal fixture",
                InstallPath = Path.Combine(root, "game")
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(game.Id, "Archive", "AKTYWNY");
            var archive = Path.Combine(root, "traversal.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(
                       archive,
                       System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("../../outside.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("outside");
            }
            mod = mod with { ArchivePath = archive };
            await repository.UpsertAsync(mod);

            var snapshot = await new ModConflictService(paths).RefreshAsync(game.Id);
            var gameRoot = Path.GetFullPath(game.InstallPath);
            Assert.DoesNotContain(snapshot.Files, file =>
                !file.DestinationPath.StartsWith(gameRoot, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(snapshot.Files, file =>
                file.SourcePath.Contains("../../", StringComparison.Ordinal)
                && file.DestinationPath.Contains("outside.txt", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ConflictCore_DeduplicatesDeclaredAndFileEdgesAndIsolatesGames()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var firstGame = new Game { Name = "First", InstallPath = Path.Combine(root, "first") };
            var secondGame = new Game { Name = "Second", InstallPath = Path.Combine(root, "second") };
            await new SqliteGameRepository(paths).UpsertAsync(firstGame);
            await new SqliteGameRepository(paths).UpsertAsync(secondGame);
            var repository = new SqliteModRepository(paths);

            var source = CreateMod(firstGame.Id, "Source", "AKTYWNY");
            source = source with
            {
                Identity = source.Identity! with
                {
                    DependencyAnalysis = new ModDependencyAnalysis
                    {
                        Status = ModDependencyAnalysisStatus.Succeeded,
                        Declarations =
                        [
                            new ModDependencyDeclaration
                            {
                                Kind = ModDependencyKind.Incompatible,
                                RawDeclaration = "incompatible",
                                TargetModId = "Target",
                                TargetName = "Target",
                                Source = "manifest.json#/incompatibilities/0",
                                Confidence = ModIdentityConfidence.Confirmed
                            }
                        ]
                    }
                }
            };
            var target = CreateMod(firstGame.Id, "Target", "AKTYWNY");
            var outside = CreateMod(secondGame.Id, "Target", "AKTYWNY");
            await repository.UpsertAsync(source);
            await repository.UpsertAsync(target);
            await repository.UpsertAsync(outside);

            var first = await new ModConflictService(paths).RefreshAsync(firstGame.Id);
            Assert.Contains(first.Edges, edge =>
                edge.State == ModConflictState.DeclaredConflict
                && edge.ModIds.Contains(source.Id)
                && edge.ModIds.Contains(target.Id));

            var duplicateCount = first.Edges.Count(edge =>
                edge.State == ModConflictState.DeclaredConflict
                && edge.ModIds.Contains(source.Id)
                && edge.ModIds.Contains(target.Id));
            Assert.Equal(1, duplicateCount);

            var second = await new ModConflictService(paths).GetSnapshotAsync(secondGame.Id);
            Assert.DoesNotContain(second.Edges, edge =>
                edge.ModIds.Contains(source.Id) || edge.ModIds.Contains(target.Id));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static bool pathInDifferentDirectory(IReadOnlyList<string> paths) =>
        paths.Count == 1;

    private static Mod CreateMod(Guid gameId, string name, string status)
    {
        var id = Guid.NewGuid();
        return new Mod
        {
            Id = id,
            GameId = gameId,
            Name = name,
            Status = status,
            Identity = new ModIdentity
            {
                RelayModId = id,
                GameId = gameId,
                Name = name,
                ContentSha256 = RepeatHex(id.GetHashCode().ToString("X")),
                ArchiveSha256 = RepeatHex(id.GetHashCode().ToString("X")),
                WorkContentSignature = "work",
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow
            }
        };
    }

    private static async Task InsertDeploymentAsync(
        AppDataPaths paths,
        Guid gameId,
        Guid modId,
        string source,
        string destination,
        string sha256,
        bool writeDestination = true)
    {
        var content = Enumerable.Repeat((byte)sha256[0], 16).ToArray();
        if (writeDestination)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllBytesAsync(destination, content);
        }
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = paths.DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DeploymentRegistry
                (GameId, ModId, FileName, SourcePath, DestinationPath, Method, Sha256, Size, DeployedAt)
            VALUES
                ($gameId, $modId, $fileName, $source, $destination, 'COPY', $sha256, 16, $deployedAt);
            """;
        command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
        command.Parameters.AddWithValue("$modId", modId.ToString("D"));
        command.Parameters.AddWithValue("$fileName", Path.GetFileName(destination));
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$destination", destination);
        command.Parameters.AddWithValue("$sha256", Convert.ToHexString(SHA256.HashData(content)));
        command.Parameters.AddWithValue("$deployedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertSyntheticModsAsync(
        AppDataPaths paths,
        Guid gameId,
        int count)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO Mods (
                Id, GameId, Name, AddedAt, ArchiveSize, Format, ModType, Status,
                CopiedFilesJson, BackupFilesJson, DeploymentFilesJson, DeploymentMethod)
            VALUES (
                $id, $gameId, $name, $addedAt, 0, 'ZIP', 'Nierozpoznany', $status,
                '[]', '[]', '[]', 'Nieznana');
            """;
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var game = command.Parameters.Add("$gameId", SqliteType.Text);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var addedAt = command.Parameters.Add("$addedAt", SqliteType.Text);
        var status = command.Parameters.Add("$status", SqliteType.Text);
        game.Value = gameId.ToString("D");
        addedAt.Value = DateTimeOffset.UtcNow.ToString("O");

        for (var index = 0; index < count; index++)
        {
            id.Value = Guid.NewGuid().ToString("D");
            name.Value = $"Mod {index}";
            status.Value = index % 2 == 0 ? "AKTYWNY" : "WYŁĄCZONY";
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static string RepeatHex(string seed)
    {
        var character = char.IsDigit(seed.LastOrDefault()) ? seed.Last() : 'a';
        return new string(character, 64);
    }

    private sealed class FixedConflictService(ModConflictSnapshot snapshot) : IModConflictService
    {
        public Task<ModConflictSnapshot> RefreshAsync(Guid gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
        public Task<(ModConflictSnapshot Snapshot, IReadOnlyDictionary<Guid, bool> Activity)> RefreshWithoutPersistingAsync(
            Guid gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult<(ModConflictSnapshot, IReadOnlyDictionary<Guid, bool>)>(
                (snapshot, new Dictionary<Guid, bool>()));
        public Task<ModConflictSnapshot> RefreshModAsync(Guid gameId, Guid modId, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
        public Task<ModConflictSnapshot> GetSnapshotAsync(Guid gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
        public Task RemoveModAsync(Guid gameId, Guid modId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FailingDependencyGraph : IModDependencyGraphRepository
    {
        public Task<ModDependencyGraphSnapshot> GetDependencyGraphSnapshotAsync(
            Guid gameId, CancellationToken cancellationToken = default) =>
            throw new IOException("Fixture graph failure.");
    }

    private sealed class FixedDependencyGraph(ModDependencyGraphSnapshot snapshot) : IModDependencyGraphRepository
    {
        public Task<ModDependencyGraphSnapshot> GetDependencyGraphSnapshotAsync(
            Guid gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
    }

    private sealed class ChangingDependencyGraph(
        ModDependencyGraphSnapshot first,
        ModDependencyGraphSnapshot second) : IModDependencyGraphRepository
    {
        private int _calls;
        public Task<ModDependencyGraphSnapshot> GetDependencyGraphSnapshotAsync(
            Guid gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_calls++ == 0 ? first : second);
    }

    private sealed class TrackingModRepository(IReadOnlyList<Mod> initial) : IModRepository
    {
        private readonly Dictionary<Guid, Mod> _mods = initial.ToDictionary(mod => mod.Id);
        public Task<IReadOnlyList<Mod>> GetByGameAsync(Guid gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Mod>>(_mods.Values.Where(mod => mod.GameId == gameId).ToArray());
        public Task UpsertAsync(Mod mod, CancellationToken cancellationToken = default)
        {
            _mods[mod.Id] = mod;
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_mods.Remove(id));
    }

    private sealed class TrackingModLibrary : IModLibraryService
    {
        public Guid? FailDisableId { get; init; }
        public Guid? ThrowDisableId { get; init; }
        public Guid? FailInstallId { get; init; }
        public List<Guid> DisableCalls { get; } = [];
        public List<Guid> InstallCalls { get; } = [];
        public Task<ModImportResult> DisableAsync(Mod mod, CancellationToken cancellationToken = default)
        {
            DisableCalls.Add(mod.Id);
            if (mod.Id == ThrowDisableId)
                throw new IOException("Fixture disable failure.");
            return Task.FromResult(Result(mod, mod.Id == FailDisableId ? "OSTRZEŻENIE" : "WYŁĄCZONY"));
        }
        public Task<ModImportResult> InstallAsync(Mod mod, string installPath, string? targetDirectory = null, CancellationToken cancellationToken = default)
        {
            InstallCalls.Add(mod.Id);
            return Task.FromResult(Result(mod, mod.Id == FailInstallId ? "BŁĄD" : "AKTYWNY"));
        }
        private static ModImportResult Result(Mod mod, string status) => new()
        {
            Name = mod.Name, ArchivePath = mod.ArchivePath ?? string.Empty, ArchiveSize = mod.ArchiveSize,
            Format = mod.Format, ModType = mod.ModType, Status = status, CopiedFiles = [], BackupFiles = []
        };
        public Task<ModVerificationResult> VerifyAsync(Mod mod, string installPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModIdentity> AnalyzeIdentityAsync(Game game, Mod mod, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool IsIdentityCurrent(Mod mod) => throw new NotSupportedException();
        public Task<ModDeploymentVerificationResult> VerifyDeploymentStateAsync(Game game, IReadOnlyList<Mod> mods, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModDeploymentRecoveryResult> RecoverOrphanedDeploymentAsync(Game game, Guid orphanModId, string destinationPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverInterruptedInstallsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModImportResult> ImportAsync(Guid gameId, string gameName, string installPath, string archivePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModImportResult> ImportLoaderPackageAsync(Guid gameId, string gameName, string installPath, string archivePath, Guid modId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModImportResult> PrepareUpdateArchiveAsync(Game game, Mod existingMod, string archivePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public string FindPakDirectory(string installPath) => throw new NotSupportedException();
        public string FindGodotModDirectory(string installPath) => throw new NotSupportedException();
        public string FindUnityModDirectory(string installPath) => throw new NotSupportedException();
        public GodotModLoaderStatus DetectGodotModLoader(string installPath) => throw new NotSupportedException();
        public BepInExInstallation DetectBepInEx(string installPath, string? executablePath = null) => throw new NotSupportedException();
        public Task<ModImportResult> InstallManagedLoaderAsync(Mod mod, string installPath, IReadOnlyCollection<string> confirmedExistingFiles, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModImportResult> WithdrawForSafeScanAsync(Mod mod, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "RelayConflictTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
