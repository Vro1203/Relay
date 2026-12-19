using System.Security.Cryptography;
using System.Text;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Connect;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModDependencyCheckTests
{
    [Fact]
    public async Task Check_ReportsDependencyStatesTransitiveFailuresCyclesAndPersistsResults()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game
            {
                Name = "Dependency check fixture",
                InstallPath = root,
                Version = "2.0.0"
            };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var aId = Guid.NewGuid();
            var bId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var packageId = Guid.NewGuid();
            var disabledId = Guid.NewGuid();
            var ambiguousOneId = Guid.NewGuid();
            var ambiguousTwoId = Guid.NewGuid();
            var failedId = Guid.NewGuid();

            var a = CreateMod(game.Id, aId, "Source A", "source-a",
            [
                Declaration(ModDependencyKind.Required, "versioned-target", ">=2.0.0",
                    ModDependencyVersionConstraintKind.Range),
                Declaration(ModDependencyKind.Required, "versioned-target", "<1.0.0",
                    ModDependencyVersionConstraintKind.Range),
                Declaration(ModDependencyKind.Required, "disabled-target"),
                Declaration(ModDependencyKind.Required, "missing-target"),
                Declaration(ModDependencyKind.Optional, "optional-target"),
                Declaration(ModDependencyKind.Required, "source-b"),
                Declaration(ModDependencyKind.Required, "duplicate-plugin"),
                Declaration(ModDependencyKind.Incompatible, "source-b"),
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.Required,
                    TargetKind = ModDependencyTargetKind.Package,
                    TargetPackageId = "package-target",
                    TargetVersion = "1.0.0",
                    VersionConstraintKind = ModDependencyVersionConstraintKind.Exact,
                    RawDeclaration = "Fixture-PackageTarget-1.0.0",
                    Source = "manifest.json#/dependencies/0",
                    Confidence = ModIdentityConfidence.Confirmed
                },
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.Required,
                    TargetKind = ModDependencyTargetKind.Package,
                    TargetPackageId = "package-target",
                    TargetVersion = "1.0.0",
                    RawDeclaration = "Fixture-PackageTarget-1.0.0",
                    Source = "manifest.json#/dependencies/1",
                    Confidence = ModIdentityConfidence.Confirmed
                },
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.Required,
                    TargetKind = ModDependencyTargetKind.Package,
                    TargetPackageId = "package-target",
                    TargetVersion = "2.0.0",
                    RawDeclaration = "Fixture-PackageTarget-2.0.0",
                    Source = "manifest.json#/dependencies/2",
                    Confidence = ModIdentityConfidence.Confirmed
                },
                Declaration(ModDependencyKind.GameVersion, "2.1.0", ">=3.0.0",
                    ModDependencyVersionConstraintKind.Range),
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.LoaderVersion,
                    TargetKind = ModDependencyTargetKind.Loader,
                    TargetName = "BepInEx",
                    TargetValue = "BepInEx",
                    RawDeclaration = "BepInEx >=5.0.0",
                    VersionRequirement = "5.0.0",
                    VersionConstraintKind = ModDependencyVersionConstraintKind.Minimum,
                    Source = "plugin.dll#/VerifyLoaderVersion",
                    Confidence = ModIdentityConfidence.Confirmed
                }
            ]);
            var b = CreateMod(game.Id, bId, "Source B", "source-b",
            [
                Declaration(ModDependencyKind.Required, "source-a"),
                Declaration(ModDependencyKind.Required, "deep-missing")
            ]);
            var versionedTarget = CreateMod(game.Id, versionId, "Version target", "versioned-target",
                [], version: "1.0.0");
            var packageTarget = CreateMod(game.Id, packageId, "Package target", "package-target",
                [], version: "2.0.0");
            var disabledTarget = CreateMod(game.Id, disabledId, "Disabled target", "disabled-target",
                [], status: "WYŁĄCZONY");
            var ambiguousOne = CreateMod(game.Id, ambiguousOneId, "Ambiguous one", "package-one",
                [], plugins: [Plugin("duplicate-plugin")]);
            var ambiguousTwo = CreateMod(game.Id, ambiguousTwoId, "Ambiguous two", "package-two",
                [], plugins: [Plugin("duplicate-plugin")]);
            var failed = CreateMod(game.Id, failedId, "Unanalyzed", "unanalyzed", []);
            failed = failed with
            {
                Identity = failed.Identity! with
                {
                    DependencyAnalysis = new ModDependencyAnalysis
                    {
                        Status = ModDependencyAnalysisStatus.Failed,
                        Diagnostics = ["fixture analysis failure"]
                    }
                }
            };
            var loader = CreateMod(game.Id, Guid.NewGuid(), "BepInEx managed", "loader",
                [], version: "5.0.0") with { ModType = "Relay Managed Loader: BepInEx" };

            foreach (var mod in new[]
                     {
                         a, b, versionedTarget, packageTarget, disabledTarget, ambiguousOne,
                         ambiguousTwo, failed, loader
                     })
            {
                var archiveDirectory = Path.Combine(root, mod.Id.ToString("N"));
                Directory.CreateDirectory(archiveDirectory);
                var archivePath = Path.Combine(archiveDirectory, "fixture.zip");
                await File.WriteAllTextAsync(archivePath, "fixture");
                var file = new FileInfo(archivePath);
                await repository.UpsertAsync(mod with
                {
                    ArchivePath = archivePath,
                    Identity = mod.Identity! with
                    {
                        AnalyzedArchiveSize = file.Length,
                        AnalyzedArchiveLastWriteUtc = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero),
                        WorkContentSignature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("missing")))
                            .ToLowerInvariant()
                    }
                });
            }

            var service = new ModDependencyCheckService(
                paths,
                new ModDependencyGraphService(repository));
            var checkedRecords = await service.CheckAsync(
                game,
                await repository.GetByGameAsync(game.Id),
                new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });
            var aRecord = Assert.Single(checkedRecords, record => record.SourceModId == aId);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "versioned-target"
                && result.Status == ModDependencyCheckStatus.VersionMismatch
                && result.Reason.Contains("sprzeczne", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "package-target"
                && result.RequiredVersion == "1.0.0"
                && result.ActualVersion == "2.0.0"
                && result.VersionConstraintKind == ModDependencyVersionConstraintKind.Exact
                && result.Status == ModDependencyCheckStatus.VersionMismatch);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "package-target"
                && result.RequiredVersion == "1.0.0"
                && result.ActualVersion == "2.0.0"
                && result.VersionConstraintKind == ModDependencyVersionConstraintKind.Unknown
                && result.Status == ModDependencyCheckStatus.Unknown);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "package-target"
                && result.RequiredVersion == "2.0.0"
                && result.ActualVersion == "2.0.0"
                && result.VersionConstraintKind == ModDependencyVersionConstraintKind.Unknown
                && result.Status == ModDependencyCheckStatus.Satisfied);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "disabled-target"
                && result.Status == ModDependencyCheckStatus.Disabled);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "missing-target"
                && result.Status == ModDependencyCheckStatus.Missing);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "optional-target"
                && result.Status == ModDependencyCheckStatus.OptionalMissing
                && !result.IsProblem);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "duplicate-plugin"
                && result.Status == ModDependencyCheckStatus.Ambiguous);
            Assert.Contains(aRecord.Results, result =>
                result.Kind == ModDependencyKind.Incompatible
                && result.Status == ModDependencyCheckStatus.Conflict);
            Assert.Contains(aRecord.Results, result =>
                result.Kind == ModDependencyKind.GameVersion
                && result.Status == ModDependencyCheckStatus.VersionMismatch);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "deep-missing"
                && result.Depth == 1
                && result.Status == ModDependencyCheckStatus.Missing);
            Assert.Contains(aRecord.Results, result =>
                result.TargetIdentifier == "source-b"
                && result.Status == ModDependencyCheckStatus.Satisfied);
            Assert.Contains(aRecord.Results, result =>
                result.Kind == ModDependencyKind.LoaderVersion
                && result.Status == ModDependencyCheckStatus.Satisfied
                && result.ActualVersion == "5.0.0");
            Assert.Equal(new[] { aId, bId }.Order(), aRecord.CycleModIds.Order());
            Assert.DoesNotContain(aRecord.Results, result =>
                result.Status == ModDependencyCheckStatus.Conflict
                && result.Reason.Contains("cycle", StringComparison.OrdinalIgnoreCase));

            var failedRecord = Assert.Single(checkedRecords, record => record.SourceModId == failedId);
            Assert.Contains(failedRecord.Results, result =>
                result.Status == ModDependencyCheckStatus.Unknown
                && result.Kind == ModDependencyKind.Analysis
                && result.AnalysisStatus == ModDependencyAnalysisStatus.Failed
                && result.IsProblem);

            var restored = await new ModDependencyCheckService(
                    paths,
                    new ModDependencyGraphService(new SqliteModRepository(paths)))
                .GetResultsAsync(game.Id);
            Assert.Equal(checkedRecords.Count, restored.Count);
            var restoredA = Assert.Single(restored, record => record.SourceModId == aId);
            Assert.Equal(aRecord.CheckedAt, restoredA.CheckedAt);
            Assert.Equal(aRecord.CycleModIds.Order(), restoredA.CycleModIds.Order());
            Assert.Equal(
                aRecord.Results.Select(result => (result.Status, result.TargetIdentifier, result.Depth)),
                restoredA.Results.Select(result => (result.Status, result.TargetIdentifier, result.Depth)));
            Assert.Empty(await service.GetResultsAsync(Guid.NewGuid()));
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE ModDependencyCheckResults
                    SET ResultsJson = replace(ResultsJson, 'dependency-check-v2:', '')
                    WHERE GameId = $gameId;
                    """;
                command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                await command.ExecuteNonQueryAsync();
            }
            Assert.Empty(await service.GetResultsAsync(game.Id));
            await service.CheckAsync(
                game,
                await repository.GetByGameAsync(game.Id),
                new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });
            Assert.NotEmpty(await service.GetResultsAsync(game.Id));
            var changedArchive = (await repository.GetByGameAsync(game.Id)).Single(mod => mod.Id == bId).ArchivePath!;
            await File.AppendAllTextAsync(changedArchive, "changed");
            Assert.Empty(await service.GetResultsAsync(game.Id));

            var deploymentFailureResults = await service.CheckAsync(
                game,
                await repository.GetByGameAsync(game.Id),
                new ModDeploymentVerificationResult
                {
                    Issues =
                    [
                        new BackgroundVerificationIssue
                        {
                            GameId = game.Id,
                            GameName = game.Name,
                            ModId = bId,
                            Code = "ActiveDeploymentMissing",
                            Path = "fixture",
                            Description = "Deployment is not present."
                        }
                    ],
                    RequiredBackupPaths = []
                });
            Assert.Contains(
                Assert.Single(deploymentFailureResults, record => record.SourceModId == aId).Results,
                result => result.TargetIdentifier == "source-b"
                    && result.Status == ModDependencyCheckStatus.Missing);

            var unavailableRegistryResults = await service.CheckAsync(
                game,
                await repository.GetByGameAsync(game.Id),
                new ModDeploymentVerificationResult
                {
                    Issues =
                    [
                        new BackgroundVerificationIssue
                        {
                            GameId = game.Id,
                            GameName = game.Name,
                            Code = "DeploymentRegistryUnavailable",
                            Path = "relay.db",
                            Description = "Deployment registry cannot be read."
                        }
                    ],
                    RequiredBackupPaths = []
                });
            Assert.Contains(
                Assert.Single(unavailableRegistryResults, record => record.SourceModId == aId).Results,
                result => result.TargetIdentifier == "source-b"
                    && result.Status == ModDependencyCheckStatus.Unknown);

            await repository.UpsertAsync(versionedTarget with { Version = "2.0.0" });
            Assert.Equal("2.0.0", (await repository.GetByGameAsync(game.Id))
                .Single(mod => mod.Id == versionId).Version);
            Assert.Empty(await service.GetResultsAsync(game.Id));
            await service.CheckAsync(
                game,
                await repository.GetByGameAsync(game.Id),
                new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });
            await new SqliteGameRepository(paths).UpsertAsync(game with { Version = "2.1.0" });
            Assert.Empty(await service.GetResultsAsync(game.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_HandlesUnanalyzedSourcesDisabledOptionalModsAndRealGameVersionDeclarations()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture", InstallPath = root, Version = "2.0.0" };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var sourceId = Guid.NewGuid();
            var source = CreateMod(game.Id, sourceId, "Source", "source",
            [
                Declaration(ModDependencyKind.Optional, "disabled"),
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.GameVersion,
                    TargetKind = ModDependencyTargetKind.Game,
                    RawDeclaration = "2.0.0",
                    VersionRequirement = "2.0.0",
                    Source = "manifest.json#/extra/godot/compatible_game_version/0",
                    Confidence = ModIdentityConfidence.Confirmed
                },
                Declaration(ModDependencyKind.Required, "source") with { IsSelfReference = true }
            ]);
            var disabled = CreateMod(game.Id, Guid.NewGuid(), "Disabled", "disabled",
                [Declaration(ModDependencyKind.Required, "missing-transitive")], status: "WYŁĄCZONY");
            source = source with
            {
                Identity = source.Identity! with
                {
                    DependencyAnalysis = source.Identity!.DependencyAnalysis with
                    {
                        Status = ModDependencyAnalysisStatus.Ambiguous,
                        Diagnostics = ["Mod deklaruje zależność od samego siebie: source."]
                    }
                }
            };
            var unanalyzed = CreateMod(game.Id, Guid.NewGuid(), "Unanalyzed", "unanalyzed", []);
            unanalyzed = unanalyzed with
            {
                Identity = unanalyzed.Identity! with
                {
                    DependencyAnalysis = new ModDependencyAnalysis { Status = ModDependencyAnalysisStatus.NotAnalyzed }
                }
            };
            foreach (var mod in new[] { source, disabled, unanalyzed })
                await repository.UpsertAsync(mod);

            var records = await new ModDependencyCheckService(paths, new ModDependencyGraphService(repository))
                .CheckAsync(game, await repository.GetByGameAsync(game.Id),
                    new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });
            var results = Assert.Single(records, item => item.SourceModId == sourceId).Results;
            Assert.Contains(results, item => item.Kind == ModDependencyKind.GameVersion
                && item.Status == ModDependencyCheckStatus.Satisfied && item.ActualVersion == "2.0.0");
            Assert.Contains(results, item => item.TargetIdentifier == "disabled"
                && item.Status == ModDependencyCheckStatus.OptionalMissing && !item.IsProblem);
            Assert.DoesNotContain(results, item => item.TargetIdentifier == "missing-transitive");
            Assert.Contains(results, item => item.TargetIdentifier == "source"
                && item.Status == ModDependencyCheckStatus.Unknown && !item.IsProblem);
            Assert.DoesNotContain(results, item => item.IsProblem);
            var analysis = Assert.Single(Assert.Single(records, item => item.SourceModId == unanalyzed.Id).Results);
            Assert.Equal(ModDependencyKind.Analysis, analysis.Kind);
            Assert.Equal(ModDependencyCheckStatus.Unknown, analysis.Status);
            Assert.False(analysis.IsProblem);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_InspectsManuallyInstalledBepInExWithoutTreatingPartialInstallationAsMissing()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Loader fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var source = CreateMod(game.Id, Guid.NewGuid(), "Source", "source",
            [
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.LoaderVersion,
                    TargetKind = ModDependencyTargetKind.Loader,
                    TargetName = "BepInEx",
                    RawDeclaration = "BepInEx",
                    Source = "fixture",
                    Confidence = ModIdentityConfidence.Confirmed
                }
            ]);
            await repository.UpsertAsync(source);
            var service = new ModDependencyCheckService(paths, new ModDependencyGraphService(repository));
            var deployment = new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] };
            var core = Path.Combine(root, "BepInEx", "core");
            Directory.CreateDirectory(core);
            File.Copy(typeof(Mod).Assembly.Location, Path.Combine(core, "BepInEx.dll"));

            var partial = await service.CheckAsync(game, [source], deployment);
            Assert.Equal(ModDependencyCheckStatus.Unknown, Assert.Single(Assert.Single(partial).Results).Status);
            await File.WriteAllTextAsync(Path.Combine(root, "doorstop_config.ini"), "fixture");
            var mismatched = await service.CheckAsync(game, [source], deployment);
            Assert.Equal(ModDependencyCheckStatus.Unknown, Assert.Single(Assert.Single(mismatched).Results).Status);
            WriteAssembly(Path.Combine(core, "BepInEx.dll"), "BepInEx");
            var installed = await service.CheckAsync(game, [source], deployment);
            Assert.Equal(ModDependencyCheckStatus.Satisfied, Assert.Single(Assert.Single(installed).Results).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_InspectsManuallyInstalledMelonLoader()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Melon fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var source = CreateMod(game.Id, Guid.NewGuid(), "Source", "source",
            [
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.LoaderVersion,
                    TargetKind = ModDependencyTargetKind.Loader,
                    TargetName = "MelonLoader",
                    RawDeclaration = "MelonLoader >=5.0.0",
                    VersionRequirement = "5.0.0",
                    VersionConstraintKind = ModDependencyVersionConstraintKind.Minimum,
                    Source = "fixture",
                    Confidence = ModIdentityConfidence.Confirmed
                }
            ]);
            await repository.UpsertAsync(source);
            Directory.CreateDirectory(Path.Combine(root, "MelonLoader"));
            WriteAssembly(Path.Combine(root, "MelonLoader", "MelonLoader.dll"), "MelonLoader");
            WriteAssembly(Path.Combine(root, "version.dll"), "proxy", Machine.Amd64);

            var records = await new ModDependencyCheckService(paths, new ModDependencyGraphService(repository))
                .CheckAsync(game, [source], new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });
            var result = Assert.Single(Assert.Single(records).Results);
            Assert.Equal(ModDependencyCheckStatus.Satisfied, result.Status);
            Assert.Equal("5.4.0.0", result.ActualVersion);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_DoesNotSaveResultsWhenModChangesAfterGraphRead()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Concurrent fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(game.Id, Guid.NewGuid(), "Source", "source", []);
            await repository.UpsertAsync(mod);
            var graph = new MutatingGraphService(
                new ModDependencyGraphService(repository),
                () => repository.UpsertAsync(mod with { Version = "2.0.0" }));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new ModDependencyCheckService(paths, graph).CheckAsync(
                    game,
                    [mod],
                    new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] }));
            Assert.Contains("zmieniły się", error.Message);
            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM ModDependencyCheckResults;";
            Assert.Equal(0L, await command.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_DoesNotTurnAnAbsentOptionalRequirementIntoAConflict()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Optional fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(game.Id, Guid.NewGuid(), "Source", "source",
            [
                Declaration(ModDependencyKind.Optional, "missing", "<1.0", ModDependencyVersionConstraintKind.Range),
                Declaration(ModDependencyKind.Required, "missing", ">=2.0", ModDependencyVersionConstraintKind.Range),
                Declaration(ModDependencyKind.Required, "other", ">", ModDependencyVersionConstraintKind.Range),
                Declaration(ModDependencyKind.Required, "other", "<2", ModDependencyVersionConstraintKind.Range),
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.Incompatible,
                    TargetKind = ModDependencyTargetKind.Assembly,
                    TargetName = "external-library",
                    RawDeclaration = "external-library",
                    Source = "fixture",
                    Confidence = ModIdentityConfidence.Confirmed
                }
            ]);
            await repository.UpsertAsync(mod);

            var records = await new ModDependencyCheckService(paths, new ModDependencyGraphService(repository))
                .CheckAsync(game, [mod], new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });
            var results = Assert.Single(records).Results;
            Assert.Contains(results, result => result.TargetIdentifier == "missing"
                && result.Status == ModDependencyCheckStatus.OptionalMissing && !result.IsProblem);
            Assert.Contains(results, result => result.TargetIdentifier == "missing"
                && result.Status == ModDependencyCheckStatus.Missing);
            Assert.DoesNotContain(results, result => result.TargetIdentifier == "missing"
                && result.Status == ModDependencyCheckStatus.VersionMismatch);
            Assert.Contains(results, result => result.TargetIdentifier == "external-library"
                && result.Status == ModDependencyCheckStatus.Unknown);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class MutatingGraphService(IModDependencyGraphService inner, Func<Task> mutate)
        : IModDependencyGraphService
    {
        public async Task<ModDependencyGraph> GetGraphAsync(Guid gameId, CancellationToken cancellationToken = default)
        {
            var graph = await inner.GetGraphAsync(gameId, cancellationToken);
            await mutate();
            return graph;
        }

        public async Task<ModDependencyGraph> GetGraphForPlannedModsAsync(
            Guid gameId,
            IReadOnlyList<Mod> plannedMods,
            CancellationToken cancellationToken = default)
        {
            var graph = await inner.GetGraphForPlannedModsAsync(gameId, plannedMods, cancellationToken);
            await mutate();
            return graph;
        }

        public Task<ModDependencyGraphTraversal> GetDependenciesAsync(
            Guid gameId, Guid modId, bool includeIndirect = true, bool includeOptional = true,
            CancellationToken cancellationToken = default) =>
            inner.GetDependenciesAsync(gameId, modId, includeIndirect, includeOptional, cancellationToken);

        public Task<ModDependencyGraphTraversal> GetDependentsAsync(
            Guid gameId, Guid modId, bool includeIndirect = true, bool includeOptional = true,
            CancellationToken cancellationToken = default) =>
            inner.GetDependentsAsync(gameId, modId, includeIndirect, includeOptional, cancellationToken);

        public Task<ModDependencyGraphTraversal> GetDependentsAsync(
            Guid gameId, ModDependencyTargetKind targetKind, string targetIdentifier,
            bool includeIndirect = true, bool includeOptional = true, CancellationToken cancellationToken = default) =>
            inner.GetDependentsAsync(gameId, targetKind, targetIdentifier, includeIndirect, includeOptional, cancellationToken);
    }

    [Fact]
    public async Task Check_DoesNotTreatAConfirmedEmptyAnalysisAsMissingDependencies()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Empty analysis fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(game.Id, Guid.NewGuid(), "Empty", "empty", []);
            mod = mod with
            {
                Identity = mod.Identity! with
                {
                    DependencyAnalysis = mod.Identity.DependencyAnalysis with
                    {
                        Status = ModDependencyAnalysisStatus.NoDependencies
                    }
                }
            };
            await repository.UpsertAsync(mod);

            var records = await new ModDependencyCheckService(
                    paths,
                    new ModDependencyGraphService(repository))
                .CheckAsync(
                    game,
                    [mod],
                    new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });

            Assert.Empty(Assert.Single(records).Results);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EvaluatePlanned_UsesReplacementIdentityWithoutPersistingIt()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Planned update fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var persisted = CreateMod(game.Id, Guid.NewGuid(), "Source", "source", []);
            await repository.UpsertAsync(persisted);

            var replacementIdentity = persisted.Identity! with
            {
                Version = "2.0.0",
                ContentSha256 = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes("updated-content"))).ToLowerInvariant(),
                DependencyAnalysis = new ModDependencyAnalysis
                {
                    Status = ModDependencyAnalysisStatus.Succeeded,
                    AnalyzedAt = DateTimeOffset.UtcNow,
                    Declarations = [Declaration(ModDependencyKind.Required, "new-required-dependency")]
                }
            };
            var planned = persisted with { Version = "2.0.0", Identity = replacementIdentity };
            var service = new ModDependencyCheckService(
                paths,
                new ModDependencyGraphService(repository));

            var records = await service.EvaluatePlannedAsync(game, [persisted], [planned]);

            Assert.Contains(Assert.Single(records).Results, result =>
                result.TargetIdentifier == "new-required-dependency"
                && result.Status == ModDependencyCheckStatus.Missing);
            var storedIdentity = Assert.Single(await repository.GetByGameAsync(game.Id)).Identity!;
            Assert.Equal(persisted.Identity!.ContentSha256, storedIdentity.ContentSha256);
            Assert.Empty(storedIdentity.DependencyAnalysis.Declarations);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EvaluatePlanned_RejectsGraphChangeDuringGraphRead()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Graph race", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(game.Id, Guid.NewGuid(), "Source", "source", []);
            await repository.UpsertAsync(mod);
            var graph = new MutatingGraphService(
                new ModDependencyGraphService(repository),
                async () =>
                {
                    await using var connection = new SqliteConnection(
                        new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString());
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        UPDATE ModDependencyGraphSources
                        SET ContentSha256 = 'changed'
                        WHERE GameId = $gameId AND SourceModId = $modId;
                        """;
                    command.Parameters.AddWithValue("$gameId", game.Id.ToString("D"));
                    command.Parameters.AddWithValue("$modId", mod.Id.ToString("D"));
                    Assert.Equal(1, await command.ExecuteNonQueryAsync());
                });
            var service = new ModDependencyCheckService(paths, graph);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.EvaluatePlannedAsync(game, [mod], [mod]));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("new", true)]
    [InlineData("existing", false)]
    [InlineData("inferred", false)]
    [InlineData("inactive-source", false)]
    [InlineData("inactive-target", false)]
    [InlineData("uncertain", false)]
    [InlineData("ambiguous", false)]
    [InlineData("incoming", true)]
    [InlineData("bag", true)]
    [InlineData("changed-snapshot", false)]
    public async Task PlannedUpdate_DetectsOnlyNewConfirmedActiveDeclaredConflicts(
        string scenario,
        bool expectedBlock)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Planned incompatibility", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var declaration = Declaration(ModDependencyKind.Incompatible, "target");
            if (scenario == "inferred")
                declaration = declaration with { Confidence = ModIdentityConfidence.Inferred };
            var source = CreateMod(game.Id, Guid.NewGuid(), "Source", "source",
                scenario is "existing" or "incoming" ? [declaration] : [],
                status: scenario is "bag" or "inactive-source" ? "WYŁĄCZONY" : "AKTYWNY");
            var target = CreateMod(game.Id, Guid.NewGuid(), "Target",
                scenario == "incoming" ? "old-target" : "target", [],
                status: scenario is "bag" or "inactive-target" ? "WYŁĄCZONY" : "AKTYWNY");
            await repository.UpsertAsync(source);
            await repository.UpsertAsync(target);
            var persisted = new List<Mod> { source, target };
            if (scenario == "ambiguous")
            {
                var duplicate = CreateMod(game.Id, Guid.NewGuid(), "Duplicate", "target", []);
                await repository.UpsertAsync(duplicate);
                persisted.Add(duplicate);
            }

            var before = persisted.Select(mod => scenario == "bag"
                ? mod with { Status = "AKTYWNY" }
                : mod).ToArray();
            var after = before.Select(mod =>
            {
                if (scenario == "incoming" && mod.Id == target.Id)
                    return mod with { Identity = mod.Identity! with { OriginalId = "target", Version = "2.0.0" } };
                if (scenario != "incoming" && mod.Id == source.Id)
                {
                    return mod with
                    {
                        Identity = mod.Identity! with
                        {
                            Version = "2.0.0",
                            DependencyAnalysis = mod.Identity.DependencyAnalysis with { Declarations = [declaration] }
                        }
                    };
                }
                return mod;
            }).ToArray();
            var service = new ModDependencyCheckService(paths, new ModDependencyGraphService(repository));
            var beforeRecords = await service.EvaluatePlannedAsync(game, persisted, before);
            var afterRecords = await service.EvaluatePlannedAsync(game, persisted, after);
            if (scenario == "changed-snapshot")
                afterRecords = afterRecords.Select(record => record with { Snapshot = "changed" }).ToArray();
            var uncertain = scenario == "uncertain" ? new HashSet<Guid> { target.Id } : [];
            var method = typeof(ModUpdateApplyService).GetMethod(
                "HasNewConfirmedDeclaredConflict", BindingFlags.Static | BindingFlags.NonPublic)!;

            if (scenario == "changed-snapshot")
            {
                var error = Assert.Throws<TargetInvocationException>(
                    () => method.Invoke(null, [beforeRecords, afterRecords, after, uncertain]));
                Assert.IsType<InvalidOperationException>(error.InnerException);
            }
            else
            {
                var blocked = Assert.IsType<bool>(method.Invoke(null, [beforeRecords, afterRecords, after, uncertain]));
                Assert.Equal(expectedBlock, blocked);
            }
            Assert.Equal(source.Identity!.DependencyAnalysis.Declarations.Count,
                (await repository.GetByGameAsync(game.Id)).Single(mod => mod.Id == source.Id)
                    .Identity!.DependencyAnalysis.Declarations.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_DoesNotReportMissingFromUnknownOrPartialAnalysis()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Incomplete analysis fixture", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var unknown = CreateMod(
                game.Id,
                Guid.NewGuid(),
                "Unknown source",
                "unknown-source",
                [Declaration(ModDependencyKind.Required, "unverified-target")]);
            unknown = unknown with
            {
                Identity = unknown.Identity! with
                {
                    DependencyAnalysis = unknown.Identity.DependencyAnalysis with
                    {
                        Status = ModDependencyAnalysisStatus.Unknown
                    }
                }
            };
            var partial = CreateMod(
                game.Id,
                Guid.NewGuid(),
                "Partial source",
                "partial-source",
                [Declaration(ModDependencyKind.Required, "partially-read-target")]);
            partial = partial with
            {
                Identity = partial.Identity! with
                {
                    DependencyAnalysis = partial.Identity.DependencyAnalysis with
                    {
                        Status = ModDependencyAnalysisStatus.Partial,
                        Diagnostics = ["One dependency manifest could not be read."]
                    }
                }
            };
            await repository.UpsertAsync(unknown);
            await repository.UpsertAsync(partial);

            var records = await new ModDependencyCheckService(
                    paths,
                    new ModDependencyGraphService(repository))
                .CheckAsync(
                    game,
                    [unknown, partial],
                    new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] });

            Assert.All(records, record =>
                Assert.DoesNotContain(record.Results, result => result.Status == ModDependencyCheckStatus.Missing));
            Assert.Contains(Assert.Single(records, item => item.SourceModId == unknown.Id).Results,
                result => result.AnalysisStatus == ModDependencyAnalysisStatus.Unknown && !result.IsProblem);
            Assert.Contains(Assert.Single(records, item => item.SourceModId == partial.Id).Results,
                result => result.AnalysisStatus == ModDependencyAnalysisStatus.Partial && result.IsProblem);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_DoesNotUseDeclarationsWhenIdentityRefreshFailed()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Stale identity fixture", InstallPath = root, EngineName = "GE" };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var repository = new SqliteModRepository(paths);
            var mod = CreateMod(
                game.Id,
                Guid.NewGuid(),
                "Stale source",
                "stale-source",
                [Declaration(ModDependencyKind.Required, "confirmed-missing")]);
            await repository.UpsertAsync(mod);

            var records = await new ModDependencyCheckService(
                    paths,
                    new ModDependencyGraphService(repository),
                    new ModLoadOrderService(paths, repository, new ModDependencyGraphService(repository),
                        new SqliteModLoadOrderRepository(paths)))
                .CheckAsync(
                    game,
                    [mod],
                    new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] },
                    new HashSet<Guid> { mod.Id });

            var result = Assert.Single(Assert.Single(records).Results);
            Assert.Equal(ModDependencyCheckStatus.Unknown, result.Status);
            Assert.DoesNotContain("confirmed-missing", result.TargetIdentifier ?? string.Empty);
            var order = await new SqliteModLoadOrderRepository(paths).GetAsync(game.Id);
            Assert.NotNull(order);
            Assert.Equal(ModLoadOrderStatus.Undetermined, order.Status);
            Assert.DoesNotContain(order.Issues, issue => issue.Kind != ModLoadOrderIssueKind.CannotDetermine);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static Mod CreateMod(
        Guid gameId,
        Guid modId,
        string name,
        string originalId,
        IReadOnlyList<ModDependencyDeclaration> declarations,
        string version = "1.0.0",
        string status = "AKTYWNY",
        IReadOnlyList<ModPluginIdentity>? plugins = null)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{modId:D}:{name}")))
            .ToLowerInvariant();
        return new Mod
        {
            Id = modId,
            GameId = gameId,
            Name = name,
            Version = version,
            Status = status,
            Identity = new ModIdentity
            {
                RelayModId = modId,
                GameId = gameId,
                OriginalId = originalId,
                Name = name,
                Version = version,
                Engine = "GE",
                ContentSha256 = hash,
                ArchiveSha256 = hash,
                WorkContentSignature = $"signature-{modId:D}",
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow,
                MetadataSource = "test fixture",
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

    private static ModPluginIdentity Plugin(string id) =>
        new()
        {
            OriginalId = id,
            Name = id,
            MetadataSource = "fixture",
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static ModDependencyDeclaration Declaration(
        ModDependencyKind kind,
        string target,
        string? requirement = null,
        ModDependencyVersionConstraintKind constraint = ModDependencyVersionConstraintKind.Unknown) =>
        new()
        {
            Kind = kind,
            TargetKind = ModDependencyTargetKind.Mod,
            TargetModId = target,
            TargetName = target,
            TargetValue = kind == ModDependencyKind.GameVersion ? target : null,
            RawDeclaration = requirement is null ? target : $"{target} {requirement}",
            VersionRequirement = requirement,
            VersionConstraintKind = constraint,
            Source = "fixture.json#/dependencies",
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"Relay.DependencyCheck.{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteAssembly(string path, string name, Machine machine = Machine.I386)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(name), new Version(5, 4, 0, 0),
            default, default, (AssemblyFlags)0, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"),
            default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var builder = new ManagedPEBuilder(
            new PEHeaderBuilder(machine: machine, imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata),
            new BlobBuilder());
        var image = new BlobBuilder();
        builder.Serialize(image);
        File.WriteAllBytes(path, image.ToArray());
    }
}
