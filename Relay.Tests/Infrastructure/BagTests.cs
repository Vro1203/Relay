using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class BagTests
{
    [Fact]
    public async Task MissingOriginalSnapshotDoesNotReportSuccessfulDeactivation()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mods = new SqliteModRepository(paths);
            var mod = new Mod { GameId = game.Id, Name = "Mod", Status = "AKTYWNY" };
            await mods.UpsertAsync(mod);
            var repository = new SqliteBagRepository(paths);
            var bags = new BagService(
                repository,
                mods,
                configuration: new BagTestConfigurationService(mods),
                gameOperations: new GameOperationState());
            var bag = await bags.CreateAsync(game.Id, "BAG", [mod.Id]);
            await repository.SetActiveStateAsync(game.Id, bag.Id, null);

            var result = await bags.DeactivateAsync(game.Id);

            Assert.False(result.Success);
            Assert.Contains("brak", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            Assert.True(Assert.Single(await bags.GetByGameAsync(game.Id)).IsActive);
            Assert.Equal("AKTYWNY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Preflight_UsesRealSnapshotsForPlannedStatusChanges()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var graph = new ModDependencyGraphService(mods);
            var orders = new SqliteModLoadOrderRepository(paths);
            var operations = new GameOperationState();
            var gateProbe = new GateProbeConflictCheck(operations);
            var game = new Game { Name = "Plan", InstallPath = root, EngineName = "GE" };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "fixture");
            var mod = new Mod { GameId = game.Id, Name = "Mod", ArchivePath = archive, Status = "WYŁĄCZONY" };
            await mods.UpsertAsync(mod);
            var bags = new BagService(
                new SqliteBagRepository(paths), mods, orders,
                configuration: new BagTestConfigurationService(mods),
                games: games,
                dependencyChecks: new ModDependencyCheckService(paths, graph),
                loadOrderService: new ModLoadOrderService(paths, mods, graph, orders),
                compatibilityService: new ModCompatibilityService(new SqliteModCompatibilityRepository(paths)),
                conflictChecks: gateProbe,
                gameOperations: operations);
            var bag = await bags.CreateAsync(game.Id, "Plan", [new BagModSelection { ModId = mod.Id, IsActive = true }]);

            var result = await bags.PreflightAsync(game.Id, bag.Id);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
            var activation = await bags.ActivateAsync(game.Id, bag.Id);
            Assert.True(activation.Success, activation.ErrorMessage);
            Assert.True(Assert.Single(await bags.GetByGameAsync(game.Id)).IsActive);
            Assert.Equal("AKTYWNY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
            var deactivation = await bags.DeactivateAsync(game.Id);
            Assert.True(deactivation.Success, deactivation.ErrorMessage);
            Assert.False(Assert.Single(await bags.GetByGameAsync(game.Id)).IsActive);
            Assert.Equal("WYŁĄCZONY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
            Assert.Contains(true, gateProbe.CompetingOperationWasBlocked);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagRefresh_UsesEachBagsOwnSavedVersion()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var mods = new SqliteModRepository(paths);
            var bags = new BagService(new SqliteBagRepository(paths), mods);
            var game = new Game { Name = "Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "content");
            var mod = new Mod { GameId = game.Id, Name = "Mod", Version = "1.0", ArchivePath = archive };
            await mods.UpsertAsync(mod);
            var first = await bags.CreateAsync(game.Id, "Old", [mod.Id]);
            await mods.UpsertAsync(mod with { Version = "2.0" });
            var second = await bags.CreateAsync(game.Id, "New", [mod.Id]);

            var saved = await bags.GetByGameAsync(game.Id);
            Assert.Equal(BagModState.Updated, saved.Single(bag => bag.Id == first.Id).Mods.Single().State);
            Assert.Equal(BagModState.Available, saved.Single(bag => bag.Id == second.Id).Mods.Single().State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagActivation_HoldsGameOperationGateAcrossPreflightAndApply()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var operations = new GameOperationState();
            var gateProbe = new GateProbeConflictCheck(operations);
            var configuration = new BagTestConfigurationService(mods);
            var game = new Game { Name = "Gate", InstallPath = root, EngineName = "GE" };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "fixture");
            var mod = new Mod { GameId = game.Id, Name = "Mod", ArchivePath = archive, Status = "WYŁĄCZONY" };
            await mods.UpsertAsync(mod);
            var bags = new BagService(
                new SqliteBagRepository(paths),
                mods,
                configuration: configuration,
                games: games,
                conflictChecks: gateProbe,
                gameOperations: operations);
            var bag = await bags.CreateAsync(
                game.Id,
                "Gate",
                [new BagModSelection { ModId = mod.Id, IsActive = true }]);

            var result = await bags.ActivateAsync(game.Id, bag.Id);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(new[] { true }, gateProbe.CompetingOperationWasBlocked);
            Assert.False(operations.IsOperationInProgress(game.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagCrud_PersistsSharesModsAndKeepsGameIsolation()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bagRepository = new SqliteBagRepository(paths);
            var bags = new BagService(bagRepository, mods);

            var gameOnePath = Path.Combine(root, "game-one");
            var gameTwoPath = Path.Combine(root, "game-two");
            Directory.CreateDirectory(gameOnePath);
            Directory.CreateDirectory(gameTwoPath);
            var gameOne = new Game { Name = "Gra 1", InstallPath = gameOnePath };
            var gameTwo = new Game { Name = "Gra 2", InstallPath = gameTwoPath };
            await games.UpsertAsync(gameOne);
            await games.UpsertAsync(gameTwo);

            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "mod content");
            var mod = new Mod
            {
                GameId = gameOne.Id,
                Name = "Współdzielony",
                Version = "1.0",
                ArchivePath = archive,
                Status = "AKTYWNY"
            };
            await mods.UpsertAsync(mod);
            await mods.UpsertAsync(new Mod
            {
                GameId = gameTwo.Id,
                Name = "Inna gra",
                Version = "9.0",
                ArchivePath = archive,
                Status = "WYŁĄCZONY"
            });

            var first = await bags.CreateAsync(gameOne.Id, "PvP", [mod.Id]);
            var second = await bags.CreateAsync(gameOne.Id, "Test", [mod.Id]);

            Assert.Equal(2, (await bags.GetByGameAsync(gameOne.Id)).Count);
            Assert.Empty(await bags.GetByGameAsync(gameTwo.Id));

            await bags.SetActiveAsync(gameOne.Id, first.Id);
            await bags.SetActiveAsync(gameOne.Id, second.Id);
            var active = (await bags.GetByGameAsync(gameOne.Id)).Single(item => item.IsActive);
            Assert.Equal(second.Id, active.Id);
            Assert.Equal(1, (await bags.GetByGameAsync(gameOne.Id)).Count(item => item.IsActive));

            await bags.SetActiveAsync(gameOne.Id, null);
            var renamed = await bags.RenameAsync(first.Id, "PvP zmieniony");
            Assert.Equal("PvP zmieniony", renamed.Name);

            await bags.UpdateAsync(second.Id, Array.Empty<Guid>());
            Assert.Empty((await bags.GetByGameAsync(gameOne.Id))
                .Single(item => item.Id == second.Id).Mods);

            await bags.SetActiveAsync(gameOne.Id, null);
            Assert.True(await bags.DeleteAsync(first.Id));
            Assert.False(await bags.DeleteAsync(Guid.NewGuid()));

            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            Assert.Single(await bags.GetByGameAsync(gameOne.Id));
            Assert.Empty((await bags.GetByGameAsync(gameTwo.Id)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagRefresh_DetectsRemovedMissingAndUpdatedMods()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bags = new BagService(new SqliteBagRepository(paths), mods);
            var game = new Game { Name = "Zmiany", InstallPath = root };
            await games.UpsertAsync(game);

            var archive = Path.Combine(root, "updated.zip");
            await File.WriteAllTextAsync(archive, "original");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Mod",
                Version = "1.0",
                ArchivePath = archive,
                Status = "AKTYWNY"
            };
            await mods.UpsertAsync(mod);
            var bag = await bags.CreateAsync(game.Id, "Zestaw", [mod.Id]);

            await mods.UpsertAsync(mod with { Version = "2.0" });
            var updated = (await bags.GetByGameAsync(game.Id)).Single();
            Assert.Equal(BagModState.Updated, updated.Mods.Single().State);

            await Task.Run(() => File.Delete(archive));
            var missing = (await bags.GetByGameAsync(game.Id)).Single();
            Assert.Equal(BagModState.Missing, missing.Mods.Single().State);

            Assert.True(await mods.DeleteAsync(mod.Id));
            var removed = (await bags.GetByGameAsync(game.Id)).Single();
            Assert.Equal(BagModState.Removed, removed.Mods.Single().State);
            Assert.True(await bags.DeleteAsync(bag.Id));
            Assert.Empty(await bags.GetByGameAsync(game.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagSelection_PersistsOnOffWithoutChangingModActivity()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bags = new BagService(new SqliteBagRepository(paths), mods);
            var game = new Game { Name = "ON OFF", InstallPath = root };
            await games.UpsertAsync(game);

            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "content");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Mod",
                Version = "1.0",
                ArchivePath = archive,
                Status = "AKTYWNY"
            };
            await mods.UpsertAsync(mod);

            var bag = await bags.CreateAsync(game.Id, "Zestaw", new[]
            {
                new BagModSelection { ModId = mod.Id, IsActive = false }
            });
            Assert.False(bag.Mods.Single().IsActive);
            Assert.Equal("AKTYWNY", (await mods.GetByGameAsync(game.Id)).Single().Status);

            var edited = await bags.UpdateAsync(bag.Id, new[]
            {
                new BagModSelection { ModId = mod.Id, IsActive = true }
            });
            Assert.True(edited.Mods.Single().IsActive);
            Assert.Equal("AKTYWNY", (await mods.GetByGameAsync(game.Id)).Single().Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagModCanBelongToManyBagsWithoutChangingCurrentState()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bags = new BagService(new SqliteBagRepository(paths), mods);
            var game = new Game { Name = "Współdzielenie", InstallPath = root };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "shared.zip");
            await File.WriteAllTextAsync(archive, "shared");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Shared",
                ArchivePath = archive,
                Status = "WYŁĄCZONY"
            };
            await mods.UpsertAsync(mod);

            await bags.CreateAsync(game.Id, "A", [mod.Id]);
            await bags.CreateAsync(game.Id, "B", [mod.Id]);
            var saved = await bags.GetByGameAsync(game.Id);

            Assert.Equal(2, saved.Count);
            Assert.All(saved, item =>
                Assert.False(item.Mods.Single().IsActive));
            Assert.Equal("WYŁĄCZONY", (await mods.GetByGameAsync(game.Id)).Single().Status);
            Assert.All(saved, item => Assert.Equal(BagModState.Available, item.Mods.Single().State));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagSwitch_RestoresOriginalConfigurationAndPersistsState()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bagRepository = new SqliteBagRepository(paths);
            var configuration = new BagTestConfigurationService(mods);
            var bags = new BagService(
                bagRepository,
                mods,
                configuration: configuration,
                gameOperations: new GameOperationState());
            var game = new Game { Name = "Switch", InstallPath = root };
            await games.UpsertAsync(game);

            var archiveA = Path.Combine(root, "a.zip");
            var archiveB = Path.Combine(root, "b.zip");
            await File.WriteAllTextAsync(archiveA, "a");
            await File.WriteAllTextAsync(archiveB, "b");
            var modA = new Mod { GameId = game.Id, Name = "A", ArchivePath = archiveA, Status = "AKTYWNY" };
            var modB = new Mod { GameId = game.Id, Name = "B", ArchivePath = archiveB, Status = "WYŁĄCZONY" };
            await mods.UpsertAsync(modA);
            await mods.UpsertAsync(modB);

            var bagA = await bags.CreateAsync(game.Id, "A only", new[]
            {
                new BagModSelection { ModId = modA.Id, IsActive = true },
                new BagModSelection { ModId = modB.Id, IsActive = false }
            });
            var bagB = await bags.CreateAsync(game.Id, "B only", new[]
            {
                new BagModSelection { ModId = modA.Id, IsActive = false },
                new BagModSelection { ModId = modB.Id, IsActive = true }
            });
            var bagC = await bags.CreateAsync(game.Id, "Both off", new[]
            {
                new BagModSelection { ModId = modA.Id, IsActive = false },
                new BagModSelection { ModId = modB.Id, IsActive = false }
            });

            var activatedA = await bags.ActivateAsync(game.Id, bagA.Id);
            Assert.True(activatedA.Success);
            Assert.Equal("AKTYWNY", (await mods.GetByGameAsync(game.Id)).Single(item => item.Id == modA.Id).Status);
            Assert.Equal("WYŁĄCZONY", (await mods.GetByGameAsync(game.Id)).Single(item => item.Id == modB.Id).Status);

            var switched = await bags.ActivateAsync(game.Id, bagB.Id);
            Assert.True(switched.Success);
            Assert.Equal("WYŁĄCZONY", (await mods.GetByGameAsync(game.Id)).Single(item => item.Id == modA.Id).Status);
            Assert.Equal("AKTYWNY", (await mods.GetByGameAsync(game.Id)).Single(item => item.Id == modB.Id).Status);

            var switchedC = await bags.ActivateAsync(game.Id, bagC.Id);
            Assert.True(switchedC.Success);
            Assert.Equal("WYŁĄCZONY", (await mods.GetByGameAsync(game.Id)).Single(item => item.Id == modA.Id).Status);
            Assert.Equal("WYŁĄCZONY", (await mods.GetByGameAsync(game.Id)).Single(item => item.Id == modB.Id).Status);
            Assert.Single(await bags.GetByGameAsync(game.Id), item => item.IsActive);

            var deactivated = await bags.DeactivateAsync(game.Id);
            Assert.True(deactivated.Success);
            Assert.Equal("AKTYWNY", (await mods.GetByGameAsync(game.Id)).Single(item => item.Id == modA.Id).Status);
            Assert.Equal("WYŁĄCZONY", (await mods.GetByGameAsync(game.Id)).Single(item => item.Id == modB.Id).Status);

            var persisted = await bagRepository.GetSwitchStateAsync(game.Id);
            Assert.NotNull(persisted);
            Assert.Null(persisted.ActiveBagId);
            Assert.Null(persisted.PreviousSnapshotId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagSwitch_DetectsManualMismatchMissingModsAndRollback()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bagRepository = new SqliteBagRepository(paths);
            var configuration = new BagTestConfigurationService(mods);
            var bags = new BagService(
                bagRepository,
                mods,
                configuration: configuration,
                gameOperations: new GameOperationState());
            var game = new Game { Name = "Safety", InstallPath = root };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "content");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Mod",
                ArchivePath = archive,
                Status = "WYŁĄCZONY"
            };
            await mods.UpsertAsync(mod);
            var bag = await bags.CreateAsync(game.Id, "On", new[]
            {
                new BagModSelection { ModId = mod.Id, IsActive = true }
            });

            Assert.True((await bags.ActivateAsync(game.Id, bag.Id)).Success);
            await mods.UpsertAsync(mod with { Status = "WYŁĄCZONY" });
            var mismatched = (await bags.GetByGameAsync(game.Id)).Single();
            Assert.True(mismatched.IsOutOfSync);

            await bags.DeactivateAsync(game.Id);
            File.Delete(archive);
            var missing = await bags.GetByGameAsync(game.Id);
            Assert.Equal(BagModState.Missing, missing.Single().Mods.Single().State);

            var blocked = await bags.ActivateAsync(game.Id, bag.Id);
            Assert.False(blocked.Success);
            Assert.Contains("zablokowana", blocked.ErrorMessage);

            configuration.FailApply = true;
            await File.WriteAllTextAsync(archive, "restored");
            var failed = await bags.ActivateAsync(game.Id, bag.Id);
            Assert.False(failed.Success);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagActivationRollsBackWhenCancellationArrivesAfterConfigurationApply()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bagRepository = new SqliteBagRepository(paths);
            var cancellation = new CancellationTokenSource();
            var configuration = new BagTestConfigurationService(mods)
            {
                CancelAfterApply = cancellation
            };
            var bags = new BagService(
                bagRepository,
                mods,
                configuration: configuration,
                gameOperations: new GameOperationState());
            var game = new Game { Name = "Cancellation fixture", InstallPath = root };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "fixture.zip");
            await File.WriteAllTextAsync(archive, "synthetic archive");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Fixture mod",
                ArchivePath = archive,
                Status = "WYŁĄCZONY"
            };
            await mods.UpsertAsync(mod);
            var bag = await bags.CreateAsync(game.Id, "Fixture BAG",
                [new BagModSelection { ModId = mod.Id, IsActive = true }]);

            var result = await bags.ActivateAsync(game.Id, bag.Id, cancellation.Token);

            Assert.False(result.Success);
            Assert.True(result.RollbackCompleted);
            Assert.Equal("WYŁĄCZONY", (await mods.GetByGameAsync(game.Id)).Single().Status);
            var switchState = await bagRepository.GetSwitchStateAsync(game.Id);
            Assert.Null(switchState?.ActiveBagId);
            Assert.Null(switchState?.PreviousSnapshotId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagProtection_BlocksChangedArchiveAndVersionBeforeActivation()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bagRepository = new SqliteBagRepository(paths);
            var bags = new BagService(bagRepository, mods);
            var game = new Game { Name = "Protection", InstallPath = root };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "protected.zip");
            await File.WriteAllTextAsync(archive, "original");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Protected",
                Version = "1.0",
                ArchivePath = archive,
                Status = "WYŁĄCZONY"
            };
            await mods.UpsertAsync(mod);
            var bag = await bags.CreateAsync(game.Id, "Protected BAG", new[]
            {
                new BagModSelection { ModId = mod.Id, IsActive = true }
            });

            await mods.UpsertAsync(mod with { Version = "2.0" });
            var versionPreflight = await bags.PreflightAsync(game.Id, bag.Id);
            Assert.False(versionPreflight.Success);
            Assert.Contains(versionPreflight.Issues,
                issue => issue.Kind == BagProtectionIssueKind.Version && issue.IsBlocking);

            await mods.UpsertAsync(mod with { Version = "1.0" });
            await File.WriteAllTextAsync(archive, "changed");
            var integrityPreflight = await bags.PreflightAsync(game.Id, bag.Id);
            Assert.False(integrityPreflight.Success);
            Assert.Contains(integrityPreflight.Issues,
                issue => issue.Kind == BagProtectionIssueKind.Integrity && issue.IsBlocking);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class BagTestConfigurationService(IModRepository mods) : IModConfigurationService
    {
        private readonly Dictionary<Guid, ModConfigurationSnapshot> _snapshots = [];
        public bool FailApply { get; set; }
        public CancellationTokenSource? CancelAfterApply { get; init; }

        public async Task<ModConfigurationSnapshot> SaveAsync(
            Guid gameId,
            CancellationToken cancellationToken = default)
        {
            var entries = new List<ModConfigurationEntry>();
            foreach (var mod in await mods.GetByGameAsync(gameId, cancellationToken))
            {
                entries.Add(new ModConfigurationEntry
                {
                    ModId = mod.Id,
                    Version = mod.Version,
                    IsActive = mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                });
            }
            var snapshot = new ModConfigurationSnapshot
            {
                Id = Guid.NewGuid(),
                GameId = gameId,
                CreatedAt = DateTimeOffset.UtcNow,
                Mods = entries
            };
            _snapshots[snapshot.Id] = snapshot;
            return snapshot;
        }

        public Task<ModConfigurationSnapshot> SaveWithinOperationAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            SaveAsync(gameId, cancellationToken);

        public Task<IReadOnlyList<ModConfigurationSnapshot>> GetAllAsync(
            Guid gameId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ModConfigurationSnapshot> snapshots = _snapshots.Values
                .Where(snapshot => snapshot.GameId == gameId)
                .OrderByDescending(snapshot => snapshot.CreatedAt)
                .ToArray();
            return Task.FromResult(snapshots);
        }

        public Task<ModConfigurationRestoreResult> ApplyAsync(
            Guid gameId,
            IReadOnlyDictionary<Guid, bool> desiredStates,
            CancellationToken cancellationToken = default)
        {
            if (FailApply)
            {
                return Task.FromResult(new ModConfigurationRestoreResult
                {
                    Success = false,
                    RollbackCompleted = false,
                    ErrorMessage = "Testowy błąd przełączenia."
                });
            }
            return ApplySnapshotAsync(gameId, desiredStates, cancellationToken);
        }

        public Task<ModConfigurationRestoreResult> ApplyWithinOperationAsync(
            Guid gameId,
            IReadOnlyDictionary<Guid, bool> desiredStates,
            CancellationToken cancellationToken = default) =>
            ApplyAsync(gameId, desiredStates, cancellationToken);

        public async Task<ModConfigurationRestoreResult> RestoreAsync(
            Guid gameId,
            Guid snapshotId,
            CancellationToken cancellationToken = default)
        {
            if (!_snapshots.TryGetValue(snapshotId, out var snapshot))
                return new ModConfigurationRestoreResult { Success = false, ErrorMessage = "Brak snapshotu." };
            var desired = snapshot.Mods.ToDictionary(entry => entry.ModId, entry => entry.IsActive);
            return await ApplySnapshotAsync(gameId, desired, cancellationToken);
        }

        public Task<ModConfigurationRestoreResult> RestoreWithinOperationAsync(
            Guid gameId,
            Guid snapshotId,
            CancellationToken cancellationToken = default) =>
            RestoreAsync(gameId, snapshotId, cancellationToken);

        private async Task<ModConfigurationRestoreResult> ApplySnapshotAsync(
            Guid gameId,
            IReadOnlyDictionary<Guid, bool> desiredStates,
            CancellationToken cancellationToken)
        {
            var updated = new List<Mod>();
            foreach (var mod in await mods.GetByGameAsync(gameId, cancellationToken))
            {
                var desired = desiredStates.TryGetValue(mod.Id, out var isActive) && isActive;
                var status = desired ? "AKTYWNY" : "WYŁĄCZONY";
                if (!string.Equals(mod.Status, status, StringComparison.OrdinalIgnoreCase))
                {
                    var changed = mod with { Status = status };
                    await mods.UpsertAsync(changed, cancellationToken);
                    updated.Add(changed);
                }
            }
            CancelAfterApply?.Cancel();
            return new ModConfigurationRestoreResult
            {
                Success = true,
                RollbackCompleted = true,
                UpdatedMods = updated
            };
        }
    }

    private sealed class GateProbeConflictCheck(IGameOperationState operations) : IModConflictCheckService
    {
        public List<bool> CompetingOperationWasBlocked { get; } = [];

        public Task<ModConflictCheckRecord> CheckAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default)
        {
            var acquired = operations.TryBeginOperation(game.Id, out var competingOperation);
            CompetingOperationWasBlocked.Add(!acquired);
            competingOperation?.Dispose();
            return Task.FromResult(new ModConflictCheckRecord
            {
                GameId = game.Id,
                Status = ModConflictCheckStatus.NotAnalyzed,
                CheckedAt = DateTimeOffset.UtcNow,
                Snapshot = "gate-probe"
            });
        }

        public Task<ModConflictCheckRecord> CheckCurrentContentWithoutPersistingAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModConflictCheckRecord>(new NotSupportedException());

        public Task<ModConflictResolutionPlan> CreateResolutionPlanAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            IReadOnlyCollection<Guid>? candidateKeepModIds = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModConflictResolutionPlan>(new NotSupportedException());

        public Task<ModConflictApplyResult> ApplyResolutionAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            ModConflictResolutionPlan plan,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModConflictApplyResult>(new NotSupportedException());
    }

    private static string CreateTemporaryDirectory()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "RelayBagTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
