using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Logging;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModLoadOrderTests
{
    [Fact]
    public async Task EvaluatePlanned_UsesPersistedSnapshotAndRejectsChangedModData()
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            var mod = CreateMod(fixture.Game, "Mod", "mod", [], "WYŁĄCZONY");
            await AddAsync(fixture, mod);
            var persisted = Assert.Single(await fixture.Repository.GetByGameAsync(fixture.Game.Id));
            var planned = persisted with { Status = "AKTYWNY" };

            var result = await fixture.Service.EvaluatePlannedAsync(fixture.Game, [planned]);
            Assert.Contains(mod.Id, result.PredictedModIds);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await fixture.Repository.GetByGameAsync(fixture.Game.Id)).Status);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Service.EvaluatePlannedAsync(fixture.Game, [planned with { Name = "Changed" }]));
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task EvaluatePlanned_UsesReplacementIdentityForUpdatedLoadRules()
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            var source = CreateMod(fixture.Game, "Source", "source", []);
            var dependency = CreateMod(fixture.Game, "Dependency", "dependency", []);
            await AddAsync(fixture, source, dependency);
            var persistedMods = await fixture.Repository.GetByGameAsync(fixture.Game.Id);
            var persistedSource = persistedMods.Single(mod => mod.Id == source.Id);
            var replacementIdentity = persistedSource.Identity! with
            {
                Version = "2.0.0",
                ContentSha256 = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes("updated-source"))).ToLowerInvariant(),
                DependencyAnalysis = persistedSource.Identity.DependencyAnalysis with
                {
                    Declarations = [Dependency(ModDependencyKind.Required, "dependency")]
                }
            };
            var plannedMods = persistedMods
                .Select(mod => mod.Id == source.Id
                    ? mod with { Version = "2.0.0", Identity = replacementIdentity }
                    : mod)
                .ToArray();

            var result = await fixture.Service.EvaluatePlannedAsync(fixture.Game, plannedMods);

            AssertBefore(result, dependency, source);
            Assert.Equal("1.0.0", Assert.Single(await fixture.Repository.GetByGameAsync(fixture.Game.Id),
                mod => mod.Id == source.Id).Version);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Refresh_OrdersRequiredTransitiveOptionalAndLoadBeforeConstraints()
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            var a = CreateMod(fixture.Game, "A", "mod-a",
                [Dependency(ModDependencyKind.Required, "mod-b")]);
            var b = CreateMod(fixture.Game, "B", "mod-b",
                [Dependency(ModDependencyKind.Required, "mod-c")]);
            var c = CreateMod(fixture.Game, "C", "mod-c", []);
            var d = CreateMod(fixture.Game, "D", "mod-d",
                [Dependency(ModDependencyKind.Optional, "mod-c")]);
            var e = CreateMod(fixture.Game, "E", "mod-e",
                [Dependency(ModDependencyKind.LoadBefore, "mod-a")]);
            var f = CreateMod(fixture.Game, "F", "mod-f",
                [Dependency(ModDependencyKind.LoadAfter, "mod-c")]);
            await AddAsync(fixture, a, b, c, d, e, f);

            var order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(ModLoadOrderStatus.Ordered, order.Status);
            AssertBefore(order, c, b);
            AssertBefore(order, b, a);
            AssertBefore(order, c, d);
            AssertBefore(order, e, a);
            AssertBefore(order, c, f);
            Assert.Empty(order.UnorderedModIds);
            Assert.False(order.WasAppliedToLoader);
            Assert.Null(order.ActualModIds);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Refresh_IgnoresUnavailableOptionalDependencies()
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            var source = CreateMod(fixture.Game, "Source", "source",
                [Dependency(ModDependencyKind.Optional, "disabled")]);
            var disabled = CreateMod(fixture.Game, "Disabled", "disabled", [], "WYŁĄCZONY");
            var other = CreateMod(fixture.Game, "Other", "other", []);
            await AddAsync(fixture, source, disabled, other);

            var order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(ModLoadOrderStatus.Ordered, order.Status);
            Assert.Equal(2, order.PredictedModIds.Count);
            Assert.DoesNotContain(order.Constraints, item => item.Kind == ModLoadOrderConstraintKind.OptionalDependency);
            Assert.Empty(order.Issues);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Refresh_ReportsDependencyCyclesAndOpposingLoadRules()
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            var a = CreateMod(fixture.Game, "A", "a",
                [Dependency(ModDependencyKind.Required, "b")]);
            var b = CreateMod(fixture.Game, "B", "b",
                [Dependency(ModDependencyKind.Required, "a")]);
            await AddAsync(fixture, a, b);

            var order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(ModLoadOrderStatus.Cyclic, order.Status);
            var cycle = Assert.Single(order.Issues);
            Assert.Equal(ModLoadOrderIssueKind.DependencyCycle, cycle.Kind);
            Assert.Equal(new[] { a.Id, b.Id }.Order(), cycle.ModIds.Order());
            Assert.Empty(order.PredictedModIds);
            Assert.Equal(2, order.UnorderedModIds.Count);

            var contradictory = a with
            {
                Identity = a.Identity! with
                {
                    DependencyAnalysis = a.Identity.DependencyAnalysis with
                    {
                        Declarations =
                        [
                            Dependency(ModDependencyKind.Required, "b"),
                            Dependency(ModDependencyKind.LoadBefore, "b")
                        ]
                    }
                }
            };
            await fixture.Repository.UpsertAsync(contradictory);
            order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(ModLoadOrderStatus.Conflicting, order.Status);
            Assert.Contains(order.Issues, issue =>
                issue.Kind == ModLoadOrderIssueKind.ConflictingRequirements);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Refresh_AppliesMelonPriorityWithLowerNumberFirst()
    {
        var fixture = await CreateFixtureAsync("Unity");
        try
        {
            var later = CreateMod(
                fixture.Game,
                "Later",
                "later",
                [Priority(25)],
                engine: "UN",
                loader: "MelonLoader");
            var earlier = CreateMod(
                fixture.Game,
                "Earlier",
                "earlier",
                [Priority(5)],
                engine: "UN",
                loader: "MelonLoader");
            await AddAsync(fixture, later, earlier);

            var order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(ModLoadOrderStatus.Ordered, order.Status);
            AssertBefore(order, earlier, later);
            Assert.Contains(order.Constraints, item =>
                item.Kind == ModLoadOrderConstraintKind.LoaderPriority
                && item.BeforeModId == earlier.Id
                && item.AfterModId == later.Id);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Refresh_DoesNotTreatMalformedMelonPriorityAsDefault()
    {
        var fixture = await CreateFixtureAsync("UN");
        try
        {
            var malformed = new ModDependencyDeclaration
            {
                Kind = ModDependencyKind.LoadPriority,
                RawDeclaration = "[MelonPriority(\"invalid\")]",
                TargetKind = ModDependencyTargetKind.Loader,
                TargetName = "MelonLoader",
                TargetValue = "invalid",
                Source = "MelonLoader MelonPriority",
                Confidence = ModIdentityConfidence.Confirmed
            };
            var a = CreateMod(fixture.Game, "A", "a", [malformed],
                engine: "UN", loader: "MelonLoader");
            var b = CreateMod(fixture.Game, "B", "b", [Priority(-10)],
                engine: "UN", loader: "MelonLoader");
            await AddAsync(fixture, a, b);

            var order = await fixture.Service.RefreshAsync(fixture.Game);

            Assert.Equal(ModLoadOrderStatus.Undetermined, order.Status);
            Assert.Equal(new[] { a.Id, b.Id }, order.PredictedModIds);
            Assert.Contains(order.Issues, issue =>
                issue.Kind == ModLoadOrderIssueKind.CannotDetermine
                && issue.Reason.Contains("prawidłowego priorytetu", StringComparison.Ordinal));
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Refresh_CollapsesSharedLibraryReferencesToOneProvider()
    {
        var fixture = await CreateFixtureAsync("Unity");
        try
        {
            var provider = CreateMod(fixture.Game, "Provider", "provider", [],
                engine: "UN",
                plugins:
                [
                    new ModPluginIdentity
                    {
                        AssemblyName = "SharedLibrary",
                        Name = "Shared Library",
                        Confidence = ModIdentityConfidence.Confirmed
                    }
                ]);
            var first = CreateMod(fixture.Game, "First", "first",
                [LibraryDependency("SharedLibrary", "plugin.dll#/references/SharedLibrary")],
                engine: "UN");
            var second = CreateMod(fixture.Game, "Second", "second",
                [LibraryDependency("SharedLibrary", "plugin.dll#/references/SharedLibrary")],
                engine: "UN");
            await AddAsync(fixture, provider, first, second);

            var order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(ModLoadOrderStatus.Ordered, order.Status);
            AssertBefore(order, provider, first);
            AssertBefore(order, provider, second);
            Assert.Single(order.PredictedModIds, id => id == provider.Id);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Refresh_PersistsPerGameAndCheckRefreshesInvalidatedResult()
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            var mod = CreateMod(fixture.Game, "One", "one", []);
            await AddAsync(fixture, mod);
            var initial = await fixture.Service.RefreshAsync(fixture.Game);
            var restored = await new SqliteModLoadOrderRepository(fixture.Paths)
                .GetAsync(fixture.Game.Id);
            Assert.NotNull(restored);
            Assert.Equal(initial.Snapshot, restored.Snapshot);
            Assert.Equal(initial.PredictedModIds, restored.PredictedModIds);
            Assert.Equal(initial.Status, restored.Status);

            var checks = new ModDependencyCheckService(
                fixture.Paths,
                fixture.Graph,
                fixture.Service);
            await checks.CheckAsync(
                fixture.Game,
                [mod],
                new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });
            Assert.NotNull(await fixture.Service.GetAsync(fixture.Game.Id));

            await fixture.Repository.UpsertAsync(mod with { Name = "Updated" });
            Assert.Null(await fixture.Service.GetAsync(fixture.Game.Id));
            var refreshed = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.NotEqual(initial.Snapshot, refreshed.Snapshot);
            Assert.Contains(mod.Id, refreshed.PredictedModIds);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Theory]
    [InlineData(0, ModLoadOrderStatus.NotRequired)]
    [InlineData(1, ModLoadOrderStatus.NotRequired)]
    [InlineData(2, ModLoadOrderStatus.Undetermined)]
    public async Task Refresh_RequiresUnrealMountRulesOnlyForNontrivialOrder(
        int activeCount, ModLoadOrderStatus expected)
    {
        var fixture = await CreateFixtureAsync("Unreal Engine");
        try
        {
            await AddAsync(fixture, Enumerable.Range(0, activeCount)
                .Select(index => CreateMod(fixture.Game, $"UE mod {index}", $"ue-{index}", [], engine: "UE"))
                .ToArray());

            var order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(expected, order.Status);
            if (expected == ModLoadOrderStatus.NotRequired)
                Assert.Empty(order.Issues);
            else
            {
                Assert.Empty(order.PredictedModIds);
                Assert.Equal(ModLoadOrderIssueKind.CannotDetermine, Assert.Single(order.Issues).Kind);
            }
            Assert.False(order.WasAppliedToLoader);
            Assert.Null(order.ActualModIds);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Theory]
    [InlineData(ModDependencyTargetKind.Library, ModLoadOrderStatus.Undetermined)]
    [InlineData(ModDependencyTargetKind.Mod, ModLoadOrderStatus.Invalid)]
    public async Task Refresh_SingleModWithExternalRequirementIsNotTrivial(
        ModDependencyTargetKind targetKind, ModLoadOrderStatus expected)
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            await AddAsync(fixture, CreateMod(fixture.Game, "A", "a",
                [Dependency(ModDependencyKind.Required, "external") with { TargetKind = targetKind }]));

            var order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(expected, order.Status);
            Assert.Equal(expected == ModLoadOrderStatus.Invalid
                ? ModLoadOrderIssueKind.InvalidOrder : ModLoadOrderIssueKind.CannotDetermine,
                Assert.Single(order.Issues).Kind);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Theory]
    [InlineData(null, ModLoadOrderStatus.Undetermined)]
    [InlineData("Third-party loader", ModLoadOrderStatus.Unsupported)]
    public async Task Refresh_DistinguishesMissingMetadataFromAnUnsupportedLoader(
        string? loader, ModLoadOrderStatus expected)
    {
        var fixture = await CreateFixtureAsync("UN");
        try
        {
            var mod = CreateMod(fixture.Game, "A", "a", [], engine: "UN", loader: loader);
            await AddAsync(fixture, mod with
            {
                Identity = mod.Identity! with { DependencyAnalysis = new ModDependencyAnalysis() }
            }, CreateMod(fixture.Game, "B", "b", [], engine: "UN", loader: "BepInEx"));

            var order = await fixture.Service.RefreshAsync(fixture.Game);
            Assert.Equal(expected, order.Status);
            Assert.DoesNotContain(order.Issues, issue => issue.Kind != ModLoadOrderIssueKind.CannotDetermine);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Refresh_DoesNotConfirmMissingTargetsFromPartialAnalysis()
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            var unknown = CreateMod(fixture.Game, "Partial mod", "partial",
                [Dependency(ModDependencyKind.Required, "unknown")]);
            await AddAsync(fixture, unknown with
            {
                Identity = unknown.Identity! with
                {
                    DependencyAnalysis = unknown.Identity!.DependencyAnalysis with
                    {
                        Status = ModDependencyAnalysisStatus.Partial
                    }
                }
            });

            var order = await fixture.Service.RefreshAsync(fixture.Game);

            Assert.Equal(ModLoadOrderStatus.Undetermined, order.Status);
            Assert.Equal(ModLoadOrderIssueKind.CannotDetermine, Assert.Single(order.Issues).Kind);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    [Fact]
    public async Task Check_PersistsDeduplicatedLoadOrderNotificationsAndResolvesThem()
    {
        var fixture = await CreateFixtureAsync("GE");
        try
        {
            var a = CreateMod(fixture.Game, "A", "a",
                [Dependency(ModDependencyKind.Required, "b")]);
            var b = CreateMod(fixture.Game, "B", "b",
                [Dependency(ModDependencyKind.Required, "a")]);
            await AddAsync(fixture, a, b);
            var checks = new ModDependencyCheckService(
                fixture.Paths,
                fixture.Graph,
                fixture.Service);
            var running = new NotRunningDetector();
            var library = new ModLibraryService(fixture.Paths);
            var operations = new GameOperationState();
            var notifications = new DependencyNotificationService(
                fixture.Paths,
                new SqliteGameRepository(fixture.Paths),
                fixture.Repository,
                library,
                checks,
                new SafeScanService(
                    fixture.Paths,
                    fixture.Repository,
                    library,
                    new RelayShieldService(fixture.Paths),
                    runningGameDetector: running,
                    gameOperations: operations),
                running,
                operations,
                new FileOperationLogger(fixture.Paths),
                fixture.Service);
            var deployment = new ModDeploymentVerificationResult
            {
                Issues = [],
                RequiredBackupPaths = []
            };

            var records = await checks.CheckAsync(fixture.Game, [a, b], deployment);
            var found = await notifications.SynchronizeAsync(fixture.Game, [a, b], records);
            var cycle = Assert.Single(found, item => item.LoadOrderIssue is not null);
            Assert.True(cycle.IsActive);
            Assert.Contains("A", cycle.LoadOrderIssue!.ModNames);
            Assert.Contains("B", cycle.LoadOrderIssue.ModNames);
            Assert.Contains("cykliczną", cycle.LoadOrderIssue.Reason);
            Assert.False(string.IsNullOrWhiteSpace(cycle.LoadOrderIssue.Action));
            Assert.True(await notifications.AcknowledgeAsync(cycle.Id, cycle.UpdatedAt));

            records = await checks.CheckAsync(fixture.Game, [a, b], deployment);
            found = await notifications.SynchronizeAsync(fixture.Game, [a, b], records);
            var unchanged = Assert.Single(found, item => item.Id == cycle.Id);
            Assert.True(unchanged.IsActive);
            Assert.True(unchanged.IsRead);
            Assert.Single(found, item => item.LoadOrderIssue is not null);

            await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO DependencyNotifications
                        (Id, GameId, ModId, PayloadJson, Signature, IsActive, IsRead, FirstSeenAt, UpdatedAt)
                    SELECT 'legacy-uncertainty', GameId, ModId,
                           json_set(PayloadJson, '$.loadOrderIssue.kind', $kind),
                           Signature, 1, 0, FirstSeenAt, UpdatedAt
                    FROM DependencyNotifications WHERE Id = $cycle;
                    """;
                command.Parameters.AddWithValue("$kind", (int)ModLoadOrderIssueKind.CannotDetermine);
                command.Parameters.AddWithValue("$cycle", cycle.Id);
                await command.ExecuteNonQueryAsync();
            }
            await new SqliteDatabaseInitializer(fixture.Paths).InitializeAsync();
            var remaining = Assert.Single(await notifications.GetAllAsync(), item => item.LoadOrderIssue is not null);
            Assert.Equal(cycle.Id, remaining.Id);
            Assert.True(remaining.IsActive);
            Assert.True(remaining.IsRead);

            var c = CreateMod(fixture.Game, "C", "c",
                [Dependency(ModDependencyKind.Required, "absent")]);
            await AddAsync(fixture, c);
            await fixture.Repository.UpsertAsync(a with
            {
                Identity = a.Identity! with
                {
                    DependencyAnalysis = a.Identity.DependencyAnalysis with { Status = ModDependencyAnalysisStatus.Partial }
                }
            });
            var currentMods = await fixture.Repository.GetByGameAsync(fixture.Game.Id);
            Assert.Equal(ModLoadOrderStatus.Invalid, (await fixture.Service.RefreshAsync(fixture.Game)).Status);
            found = await notifications.SynchronizeLoadOrderAsync(fixture.Game, currentMods);
            Assert.Contains(found, item => item.LoadOrderIssue?.Kind == ModLoadOrderIssueKind.InvalidOrder && item.IsActive);
            Assert.True(Assert.Single(found, item => item.Id == cycle.Id).IsActive);
            await fixture.Repository.DeleteAsync(c.Id);

            var updatedA = a with
            {
                Identity = a.Identity! with
                {
                    DependencyAnalysis = a.Identity.DependencyAnalysis with { Declarations = [] }
                }
            };
            await fixture.Repository.UpsertAsync(updatedA);
            currentMods = await fixture.Repository.GetByGameAsync(fixture.Game.Id);
            records = await checks.CheckAsync(fixture.Game, currentMods, deployment);
            found = await notifications.SynchronizeAsync(fixture.Game, currentMods, records);
            Assert.False(Assert.Single(found, item => item.Id == cycle.Id).IsActive);

            await fixture.Repository.UpsertAsync(updatedA with
            {
                Identity = updatedA.Identity! with { DependencyAnalysis = new ModDependencyAnalysis() }
            });
            currentMods = await fixture.Repository.GetByGameAsync(fixture.Game.Id);
            Assert.Equal(ModLoadOrderStatus.Undetermined, (await fixture.Service.RefreshAsync(fixture.Game)).Status);
            found = await notifications.SynchronizeLoadOrderAsync(fixture.Game, currentMods);
            Assert.DoesNotContain(found, item => item.LoadOrderIssue?.Kind == ModLoadOrderIssueKind.CannotDetermine);
        }
        finally
        {
            await DeleteFixtureAsync(fixture);
        }
    }

    private sealed record Fixture(
        string Root,
        AppDataPaths Paths,
        Game Game,
        SqliteModRepository Repository,
        ModDependencyGraphService Graph,
        ModLoadOrderService Service);

    private static async Task<Fixture> CreateFixtureAsync(string engine)
    {
        var root = Path.Combine(Path.GetTempPath(), $"Relay.LoadOrder.{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var paths = new AppDataPaths(root);
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        var game = new Game
        {
            Name = "Load order fixture",
            InstallPath = root,
            EngineName = engine
        };
        await new SqliteGameRepository(paths).UpsertAsync(game);
        var repository = new SqliteModRepository(paths);
        var graph = new ModDependencyGraphService(repository);
        var service = new ModLoadOrderService(
            paths,
            repository,
            graph,
            new SqliteModLoadOrderRepository(paths));
        return new Fixture(root, paths, game, repository, graph, service);
    }

    private static async Task AddAsync(Fixture fixture, params Mod[] mods)
    {
        foreach (var mod in mods)
            await fixture.Repository.UpsertAsync(mod);
    }

    private static Mod CreateMod(
        Game game,
        string name,
        string originalId,
        IReadOnlyList<ModDependencyDeclaration> declarations,
        string status = "AKTYWNY",
        string engine = "GE",
        string? loader = null,
        IReadOnlyList<ModPluginIdentity>? plugins = null)
    {
        var id = Guid.NewGuid();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString("D"))))
            .ToLowerInvariant();
        return new Mod
        {
            Id = id,
            GameId = game.Id,
            Name = name,
            Version = "1.0.0",
            Status = status,
            Identity = new ModIdentity
            {
                RelayModId = id,
                GameId = game.Id,
                OriginalId = originalId,
                Name = name,
                Version = "1.0.0",
                Engine = engine,
                RequiredModLoader = loader,
                ContentSha256 = hash,
                ArchiveSha256 = hash,
                WorkContentSignature = $"signature-{id:D}",
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow,
                Confidence = ModIdentityConfidence.Confirmed,
                Plugins = plugins ?? [],
                DependencyAnalysis = new ModDependencyAnalysis
                {
                    Status = ModDependencyAnalysisStatus.Succeeded,
                    AnalyzedAt = DateTimeOffset.UtcNow,
                    Declarations = declarations
                }
            }
        };
    }

    private static ModDependencyDeclaration Dependency(ModDependencyKind kind, string targetId) =>
        new()
        {
            Kind = kind,
            TargetKind = ModDependencyTargetKind.Mod,
            TargetModId = targetId,
            RawDeclaration = targetId,
            Source = $"manifest.json#/{kind}/{targetId}",
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static ModDependencyDeclaration Priority(int value) =>
        new()
        {
            Kind = ModDependencyKind.LoadPriority,
            TargetKind = ModDependencyTargetKind.Loader,
            TargetValue = value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TargetName = "MelonLoader",
            RawDeclaration = value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Source = "plugin.dll#/MelonPriority",
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static ModDependencyDeclaration LibraryDependency(string name, string source) =>
        new()
        {
            Kind = ModDependencyKind.Required,
            TargetKind = ModDependencyTargetKind.Library,
            TargetName = name,
            RawDeclaration = name,
            Source = source,
            Confidence = ModIdentityConfidence.Inferred
        };

    private static void AssertBefore(ModLoadOrderRecord order, Mod before, Mod after)
    {
        Assert.True(
            Array.IndexOf(order.PredictedModIds.ToArray(), before.Id)
                < Array.IndexOf(order.PredictedModIds.ToArray(), after.Id),
            $"{before.Name} must precede {after.Name}.");
    }

    private sealed class NotRunningDetector : IRunningGameDetector
    {
        public Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private static async Task DeleteFixtureAsync(Fixture fixture)
    {
        SqliteConnection.ClearAllPools();
        await Task.Run(() => Directory.Delete(fixture.Root, recursive: true));
    }
}
