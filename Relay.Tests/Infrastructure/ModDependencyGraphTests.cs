using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModDependencyGraphTests
{
    [Fact]
    public async Task VerifiedManifestPackageAliasResolvesManualAdditionWithoutChangingPluginOrRelayIds()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var (game, repository) = await CreateRepositoryAsync(root);
            var source = CreateMod(game.Id, Guid.NewGuid(), "Source", "Source",
                [PackageDeclaration("Team-Library", "1.0.0", "manifest.json#/dependencies/0")]);
            var library = CreateMod(game.Id, Guid.NewGuid(), "Library", "Library", []);
            await repository.UpsertAsync(source);
            await repository.UpsertAsync(library);
            var service = new ModDependencyGraphService(repository);
            Assert.Null(Assert.Single((await service.GetGraphAsync(game.Id)).Edges).TargetRelayModId);
            Assert.True(await repository.SaveVerifiedSourceAsync(new ModConnectSource
            {
                ModId = library.Id, GameId = game.Id,
                Platform = ConnectPlatform.Thunderstore, PlatformGameId = "fixture",
                PackageId = "Team-Library", PlatformModId = "Team-Library",
                Status = ConnectSourceStatus.Confirmed, RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
                LastVerifiedAt = DateTimeOffset.UtcNow,
                Evidence = [new ConnectSourceEvidence
                {
                    Kind = "ThunderstoreArchiveManifest", Value = "Team-Library-1.0.0",
                    Confidence = ModIdentityConfidence.Confirmed
                }]
            }));
            Assert.Equal(library.Id, Assert.Single((await service.GetGraphAsync(game.Id)).Edges).TargetRelayModId);
            Assert.Equal("Library", (await repository.GetByGameAsync(game.Id)).Single(mod => mod.Id == library.Id).Identity!.OriginalId);
            await repository.UpsertAsync(library with { Identity = library.Identity! with { Version = "2.0.0" } });
            Assert.Null(Assert.Single((await service.GetGraphAsync(game.Id)).Edges).TargetRelayModId);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task Graph_TraversesDirectIndirectOptionalAndSharedDependenciesAndFindsCycles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var (game, repository) = await CreateRepositoryAsync(root);
            var aId = Guid.NewGuid();
            var bId = Guid.NewGuid();
            var cId = Guid.NewGuid();
            var dId = Guid.NewGuid();
            var libraryId = Guid.NewGuid();
            var loaderId = Guid.NewGuid();
            var analyzedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            var a = CreateMod(game.Id, aId, "A", "mod-a",
            [
                RequiredDeclaration("mod-b", ">=2.0.0", "package.json#/dependencies/0"),
                RequiredDeclaration("mod-b", "<3.0.0", "loader.json#/dependencies/0"),
                OptionalDeclaration("mod-c", "manifest.json#/optional/0"),
                RequiredDeclaration("mod-a", null, "manifest.json#/self"),
                RelationDeclaration(ModDependencyKind.LoadBefore, "mod-c", "manifest.json#/load_before"),
                RelationDeclaration(ModDependencyKind.Incompatible, "mod-d", "manifest.json#/incompatibilities"),
                LoaderVersionDeclaration(">=5.0", "plugin-a.dll#/loader"),
                LibraryDeclaration("CommonLib", "plugin-a.dll#/AssemblyReferences/CommonLib")
            ], analyzedAt);
            var b = CreateMod(game.Id, bId, "B", "mod-b",
            [
                RequiredDeclaration("mod-d", null, "manifest.json#/dependencies/0"),
                LoaderVersionDeclaration("<6.0", "plugin-b.dll#/loader"),
                LibraryDeclaration("CommonLib", "plugin-b.dll#/AssemblyReferences/CommonLib")
            ]);
            var c = CreateMod(game.Id, cId, "C", "mod-c",
            [
                RequiredDeclaration("mod-d", null, "manifest.json#/dependencies/0"),
                LibraryDeclaration("CommonLib", "plugin-c.dll#/AssemblyReferences/CommonLib")
            ]);
            var d = CreateMod(game.Id, dId, "D", "mod-d",
            [
                RequiredDeclaration("mod-a", null, "manifest.json#/dependencies/0")
            ]);
            var library = CreateMod(
                game.Id,
                libraryId,
                "Common library",
                "library-package",
                [],
                plugins:
                [
                    new ModPluginIdentity
                    {
                        OriginalId = "common.library",
                        AssemblyName = "CommonLib",
                        Name = "CommonLib",
                        Confidence = ModIdentityConfidence.Confirmed,
                        MetadataSource = "PE metadata"
                    }
                ]);
            var loader = new Mod
            {
                Id = loaderId,
                GameId = game.Id,
                Name = "BepInEx (Relay)",
                Version = "5.4.0",
                ModType = "Relay Managed Loader: BepInEx",
                Status = "AKTYWNY"
            };

            foreach (var mod in new[] { a, b, c, d, library, loader })
                await repository.UpsertAsync(mod);

            var service = new ModDependencyGraphService(repository);
            var graph = await service.GetGraphAsync(game.Id);
            Assert.Equal(5, graph.Sources.Count);
            Assert.Equal(2, graph.Edges.Count(edge =>
                edge.SourceModId == aId
                && edge.TargetRelayModId == bId
                && edge.VersionRequirement is not null));
            Assert.Equal(analyzedAt, graph.Edges.Single(edge =>
                edge.SourceModId == aId && edge.Source == "package.json#/dependencies/0").AnalyzedAt);
            var sharedLibraryNode = Assert.Single(graph.Nodes, node =>
                node.TargetKind == ModDependencyTargetKind.Library
                && node.TargetIdentifier == "CommonLib");
            Assert.Equal(
                sharedLibraryNode.Key,
                graph.Edges.First(edge => edge.SourceModId == aId
                    && edge.TargetKind == ModDependencyTargetKind.Library).TargetNodeKey);
            Assert.Single(graph.Nodes, node =>
                node.TargetKind == ModDependencyTargetKind.Loader
                && node.TargetIdentifier == "BepInEx");
            Assert.Equal(2, graph.Edges.Count(edge =>
                edge.TargetKind == ModDependencyTargetKind.Loader
                && edge.TargetIdentifier == "BepInEx"));
            Assert.All(graph.Edges.Where(edge => edge.TargetKind == ModDependencyTargetKind.Loader),
                edge => Assert.Equal(loaderId, edge.TargetRelayModId));
            Assert.Contains(graph.Edges, edge => edge.Kind == ModDependencyKind.LoadBefore);
            Assert.Contains(graph.Edges, edge => edge.Kind == ModDependencyKind.Incompatible);
            var cycle = Assert.Single(graph.Cycles);
            Assert.Equal(new[] { aId, bId, cId, dId }.Order(), cycle.ModIds.Order());

            var dependencies = await service.GetDependenciesAsync(game.Id, aId);
            Assert.Contains(dependencies.Nodes, item => item.Node.RelayModId == bId && item.Depth == 1);
            Assert.Contains(dependencies.Nodes, item => item.Node.RelayModId == cId && item.Depth == 1);
            Assert.Contains(dependencies.Nodes, item => item.Node.RelayModId == dId && item.Depth == 2);
            Assert.Equal(2, dependencies.Edges.Count(edge =>
                edge.TargetRelayModId == bId && edge.SourceModId == aId));
            Assert.Equal(3, dependencies.Edges.Count(edge =>
                edge.TargetRelayModId == libraryId));
            Assert.Equal(2, dependencies.Edges.Count(edge =>
                edge.TargetRelayModId == loaderId));

            var requiredOnly = await service.GetDependenciesAsync(
                game.Id,
                aId,
                includeOptional: false);
            Assert.DoesNotContain(requiredOnly.Nodes, item => item.Node.RelayModId == cId);

            var dependents = await service.GetDependentsAsync(game.Id, dId);
            Assert.Contains(dependents.Nodes, item => item.Node.RelayModId == bId && item.Depth == 1);
            Assert.Contains(dependents.Nodes, item => item.Node.RelayModId == cId && item.Depth == 1);
            Assert.Contains(dependents.Nodes, item => item.Node.RelayModId == aId && item.Depth == 2);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task Graph_DoesNotResolveNamesAmbiguousIdsOrTargetsFromOtherGames()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var (game, repository) = await CreateRepositoryAsync(root);
            var otherGame = new Game
            {
                Name = "Other graph fixture",
                InstallPath = Path.Combine(root, "other")
            };
            await new SqliteGameRepository(new AppDataPaths(root)).UpsertAsync(otherGame);
            var sourceId = Guid.NewGuid();
            var source = CreateMod(game.Id, sourceId, "Same display name", "source",
            [
                RequiredDeclaration("missing-guid", null, "manifest.json#/missing"),
                RequiredDeclaration("duplicate-plugin", null, "manifest.json#/ambiguous"),
                RequiredDeclaration("inactive-mod", null, "manifest.json#/inactive"),
                new ModDependencyDeclaration
                {
                    Kind = ModDependencyKind.Required,
                    TargetKind = ModDependencyTargetKind.Mod,
                    RawDeclaration = "unparsed declaration",
                    Source = "broken.json#/dependencies/2",
                    Confidence = ModIdentityConfidence.Unknown
                }
            ]);
            var lookalike = CreateMod(game.Id, Guid.NewGuid(), "Same display name", "different-guid", []);
            var firstAmbiguous = CreateMod(
                game.Id,
                Guid.NewGuid(),
                "First provider",
                "first-package",
                [],
                plugins: [Plugin("duplicate-plugin")]);
            var secondAmbiguous = CreateMod(
                game.Id,
                Guid.NewGuid(),
                "Second provider",
                "second-package",
                [],
                plugins: [Plugin("duplicate-plugin")]);
            var inactive = CreateMod(
                game.Id,
                Guid.NewGuid(),
                "Inactive",
                "inactive-mod",
                [],
                status: "NIEZAINSTALOWANY");
            var outsideGame = CreateMod(otherGame.Id, Guid.NewGuid(), "External", "missing-guid", []);

            foreach (var mod in new[] { source, lookalike, firstAmbiguous, secondAmbiguous, inactive })
                await repository.UpsertAsync(mod);
            await repository.UpsertAsync(outsideGame);

            var graph = await new ModDependencyGraphService(repository).GetGraphAsync(game.Id);
            var missing = Assert.Single(graph.Edges, edge => edge.TargetIdentifier == "missing-guid");
            Assert.Null(missing.TargetRelayModId);
            Assert.False(missing.IsTargetAmbiguous);
            Assert.True(Assert.Single(graph.Nodes, node => node.Key == missing.TargetNodeKey).IsUnresolved);

            var ambiguous = Assert.Single(graph.Edges, edge => edge.TargetIdentifier == "duplicate-plugin");
            Assert.Null(ambiguous.TargetRelayModId);
            Assert.True(ambiguous.IsTargetAmbiguous);
            Assert.Equal(2, graph.Nodes.Count(node =>
                node.TargetKind == ModDependencyTargetKind.Mod
                && node.TargetIdentifier == "duplicate-plugin"
                && node.IsInstalled));
            var inactiveEdge = Assert.Single(graph.Edges, edge => edge.TargetIdentifier == "inactive-mod");
            Assert.Equal(inactive.Id, inactiveEdge.TargetRelayModId);
            var inactiveNode = Assert.Single(graph.Nodes, node =>
                node.Key == inactiveEdge.TargetNodeKey);
            Assert.True(inactiveNode.IsInLibrary);
            Assert.False(inactiveNode.IsInstalled);

            var unknown = Assert.Single(graph.Edges, edge => edge.TargetIdentifier is null);
            Assert.Null(unknown.TargetRelayModId);
            Assert.True(Assert.Single(graph.Nodes, node => node.Key == unknown.TargetNodeKey).IsUnresolved);
            Assert.DoesNotContain(graph.Edges, edge => edge.TargetRelayModId == outsideGame.Id);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task Graph_PersistsIdentityAndIncomingDeclarationsAfterTargetRemovalAndRefresh()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var (game, repository) = await CreateRepositoryAsync(root);
            var requesterId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            var requestTime = DateTimeOffset.UtcNow.AddHours(-1);
            var requester = CreateMod(
                game.Id,
                requesterId,
                "Requester",
                "team-requester",
                [PackageDeclaration("team-base", ">=2.1.0", "manifest.json#/dependencies/0")],
                requestTime);
            var target = CreateMod(game.Id, targetId, "Base", "team-base", []);
            await repository.UpsertAsync(requester);
            await repository.UpsertAsync(target);

            var reopenedRepository = new SqliteModRepository(new AppDataPaths(root));
            var service = new ModDependencyGraphService(reopenedRepository);
            var beforeRemoval = await service.GetGraphAsync(game.Id);
            var persistedEdge = Assert.Single(beforeRemoval.Edges);
            Assert.Equal(targetId, persistedEdge.TargetRelayModId);
            Assert.Equal(requester.Identity!.ContentSha256, persistedEdge.SourceContentSha256);
            Assert.Equal(requestTime, persistedEdge.AnalyzedAt);

            Assert.True(await reopenedRepository.DeleteAsync(targetId));
            var afterRemoval = await new ModDependencyGraphService(
                new SqliteModRepository(new AppDataPaths(root))).GetGraphAsync(game.Id);
            var retainedEdge = Assert.Single(afterRemoval.Edges);
            Assert.Equal(requesterId, retainedEdge.SourceModId);
            Assert.Null(retainedEdge.TargetRelayModId);
            Assert.True(Assert.Single(afterRemoval.Nodes, node =>
                node.Key == retainedEdge.TargetNodeKey).IsUnresolved);
            var missingTargetDependents = await new ModDependencyGraphService(
                new SqliteModRepository(new AppDataPaths(root))).GetDependentsAsync(
                    game.Id,
                    ModDependencyTargetKind.Package,
                    "team-base");
            Assert.Contains(missingTargetDependents.Nodes, item =>
                item.Node.RelayModId == requesterId && item.Depth == 1);

            var refreshedAt = DateTimeOffset.UtcNow;
            var refreshedBase = CreateMod(
                game.Id,
                requesterId,
                "Requester",
                "team-requester",
                [PackageDeclaration("team-new-base", "~3.0", "manifest.json#/dependencies/0")],
                refreshedAt);
            var refreshedRequester = refreshedBase with
            {
                Identity = refreshedBase.Identity! with
                {
                    ContentSha256 = "new-source-content-hash"
                }
            };
            await reopenedRepository.UpsertAsync(refreshedRequester);

            var afterRefresh = await new ModDependencyGraphService(reopenedRepository).GetGraphAsync(game.Id);
            var refreshedEdge = Assert.Single(afterRefresh.Edges);
            Assert.Equal("team-new-base", refreshedEdge.TargetIdentifier);
            Assert.Equal("~3.0", refreshedEdge.VersionRequirement);
            Assert.Equal("new-source-content-hash", refreshedEdge.SourceContentSha256);
            Assert.Equal(refreshedAt, refreshedEdge.AnalyzedAt);

            Assert.True(await reopenedRepository.DeleteAsync(requesterId));
            var afterSourceRemoval = await new ModDependencyGraphService(reopenedRepository).GetGraphAsync(game.Id);
            Assert.Empty(afterSourceRemoval.Edges);
            Assert.DoesNotContain(afterSourceRemoval.Sources, source => source.SourceModId == requesterId);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task GraphReadsLegacyIdentityJsonWithoutAnalysisTimestamp()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var (game, repository) = await CreateRepositoryAsync(root);
            var mod = CreateMod(
                game.Id,
                Guid.NewGuid(),
                "Legacy source",
                "legacy-source",
                [RequiredDeclaration("legacy-target", null, "manifest.json#/dependencies/0")]);
            mod = mod with
            {
                Identity = mod.Identity! with
                {
                    DependencyAnalysis = mod.Identity.DependencyAnalysis with { AnalyzedAt = null }
                }
            };
            await repository.UpsertAsync(mod);

            await using (var connection = new SqliteConnection(
                $"Data Source={new AppDataPaths(root).DatabasePath};Mode=ReadWriteCreate"))
            {
                await connection.OpenAsync();
                await using var read = connection.CreateCommand();
                read.CommandText = "SELECT IdentityJson FROM Mods WHERE Id = $id;";
                read.Parameters.AddWithValue("$id", mod.Id.ToString("D"));
                var json = JsonNode.Parse((string)(await read.ExecuteScalarAsync())!)!;
                json["DependencyAnalysis"]!.AsObject().Remove("AnalyzedAt");

                await using var update = connection.CreateCommand();
                update.CommandText = "UPDATE Mods SET IdentityJson = $identity WHERE Id = $id;";
                update.Parameters.AddWithValue("$identity", json.ToJsonString());
                update.Parameters.AddWithValue("$id", mod.Id.ToString("D"));
                await update.ExecuteNonQueryAsync();

                await using var drop = connection.CreateCommand();
                drop.CommandText = """
                    DROP TABLE ModDependencyGraphDeclarations;
                    DROP TABLE ModDependencyGraphSources;
                    """;
                await drop.ExecuteNonQueryAsync();
            }

            await new SqliteDatabaseInitializer(new AppDataPaths(root)).InitializeAsync();
            var graph = await new ModDependencyGraphService(
                new SqliteModRepository(new AppDataPaths(root))).GetGraphAsync(game.Id);
            var source = Assert.Single(graph.Sources);
            Assert.Equal(mod.Id, source.SourceModId);
            Assert.Null(source.AnalyzedAt);
            Assert.Equal(mod.Identity!.ContentSha256, source.ContentSha256);
            Assert.Equal("legacy-target", Assert.Single(graph.Edges).TargetIdentifier);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task GraphUpdate_RewritesOnlyTheChangedModDeclarations()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var (game, repository) = await CreateRepositoryAsync(root);
            var changedId = Guid.NewGuid();
            var unchangedId = Guid.NewGuid();
            var changed = CreateMod(
                game.Id,
                changedId,
                "Changed",
                "changed",
                [RequiredDeclaration("target-one", null, "changed.json#/dependencies/0")]);
            var unchanged = CreateMod(
                game.Id,
                unchangedId,
                "Unchanged",
                "unchanged",
                [RequiredDeclaration("target-two", null, "unchanged.json#/dependencies/0")]);
            await repository.UpsertAsync(changed);
            await repository.UpsertAsync(unchanged);
            var untouchedRowId = await GetDeclarationRowIdAsync(root, unchangedId);

            var refreshed = CreateMod(
                game.Id,
                changedId,
                "Changed",
                "changed",
                [RequiredDeclaration("target-three", null, "changed.json#/dependencies/0")]);
            await repository.UpsertAsync(refreshed);

            Assert.Equal(untouchedRowId, await GetDeclarationRowIdAsync(root, unchangedId));
            var graph = await new ModDependencyGraphService(repository).GetGraphAsync(game.Id);
            Assert.Contains(graph.Edges, edge =>
                edge.SourceModId == changedId && edge.TargetIdentifier == "target-three");
            Assert.Contains(graph.Edges, edge =>
                edge.SourceModId == unchangedId && edge.TargetIdentifier == "target-two");
            Assert.DoesNotContain(graph.Edges, edge =>
                edge.SourceModId == changedId && edge.TargetIdentifier == "target-one");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task Graph_UnifiesGodotUnrealAndUnityAnalyzerSnapshots()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var (game, repository) = await CreateRepositoryAsync(root);
            var godotFolder = Path.Combine(root, "godot");
            Directory.CreateDirectory(godotFolder);
            await File.WriteAllTextAsync(
                Path.Combine(godotFolder, "manifest.json"),
                """{"namespace":"GraphTeam","name":"GodotSource","version_number":"1.0","dependencies":["fixture.required"]}""");
            var godotIdentity = await AnalyzeAsync(
                game with { EngineName = "Godot" },
                Path.Combine(root, "godot.zip"),
                godotFolder);
            await repository.UpsertAsync(ToMod(game.Id, "Godot Source", godotIdentity));

            var unrealFolder = Path.Combine(root, "unreal");
            Directory.CreateDirectory(unrealFolder);
            await File.WriteAllTextAsync(
                Path.Combine(unrealFolder, "fixture.required.uplugin"),
                """{"FriendlyName":"UE provider","VersionName":"2.0"}""");
            var unrealIdentity = await AnalyzeAsync(
                game with { EngineName = "Unreal Engine" },
                Path.Combine(root, "unreal.zip"),
                unrealFolder);
            Assert.Equal(ModDependencyAnalysisStatus.Unknown, unrealIdentity.DependencyAnalysis.Status);
            Assert.Equal("UE provider", Assert.Single(unrealIdentity.Plugins).Name);
            await repository.UpsertAsync(ToMod(game.Id, "UE provider", unrealIdentity));

            var unityFolder = Path.Combine(root, "unity");
            Directory.CreateDirectory(unityFolder);
            File.Copy(
                typeof(ModDependencyGraphTests).Assembly.Location,
                Path.Combine(unityFolder, "unity-fixture.dll"));
            var unityArchive = Path.Combine(root, "unity.zip");
            CreateZip(unityArchive, ("unity-fixture.dll", typeof(ModDependencyGraphTests).Assembly.Location));
            var unityIdentity = await ModIdentityAnalyzer.AnalyzeAsync(
                game with { EngineName = "Unity" },
                Guid.NewGuid(),
                unityArchive,
                unityFolder);
            await repository.UpsertAsync(ToMod(game.Id, "Unity source", unityIdentity));

            var graph = await new ModDependencyGraphService(repository).GetGraphAsync(game.Id);
            Assert.Contains(graph.Edges, edge =>
                edge.SourceModId == godotIdentity.RelayModId
                && edge.TargetRelayModId == unrealIdentity.RelayModId
                && edge.Kind == ModDependencyKind.Required);
            Assert.Contains(graph.Edges, edge =>
                edge.SourceModId == unityIdentity.RelayModId
                && edge.TargetRelayModId == unrealIdentity.RelayModId
                && edge.Kind == ModDependencyKind.Required);
            Assert.Contains(graph.Nodes, node =>
                node.TargetKind == ModDependencyTargetKind.Mod
                && node.TargetIdentifier == "fixture.required"
                && node.RelayModId == unrealIdentity.RelayModId);
            Assert.Contains(graph.Sources, source =>
                source.SourceModId == unrealIdentity.RelayModId
                && source.Status == ModDependencyAnalysisStatus.Unknown);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static async Task<(Game Game, SqliteModRepository Repository)> CreateRepositoryAsync(
        string root)
    {
        Directory.CreateDirectory(root);
        var paths = new AppDataPaths(root);
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        var game = new Game { Name = "Graph fixture", InstallPath = root };
        await new SqliteGameRepository(paths).UpsertAsync(game);
        return (game, new SqliteModRepository(paths));
    }

    private static Mod CreateMod(
        Guid gameId,
        Guid modId,
        string name,
        string originalId,
        IReadOnlyList<ModDependencyDeclaration> declarations,
        DateTimeOffset? analyzedAt = null,
        IReadOnlyList<ModPluginIdentity>? plugins = null,
        string status = "AKTYWNY")
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{modId:D}:{name}")))
            .ToLowerInvariant();
        return new Mod
        {
            Id = modId,
            GameId = gameId,
            Name = name,
            Version = "1.0.0",
            Status = status,
            Identity = new ModIdentity
            {
                RelayModId = modId,
                GameId = gameId,
                OriginalId = originalId,
                Name = name,
                Version = "1.0.0",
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
                    AnalyzedAt = analyzedAt ?? DateTimeOffset.UtcNow,
                    Declarations = declarations
                }
            }
        };
    }

    private static ModPluginIdentity Plugin(string originalId) =>
        new()
        {
            OriginalId = originalId,
            Name = originalId,
            MetadataSource = "test fixture",
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static ModDependencyDeclaration RequiredDeclaration(
        string targetId,
        string? version,
        string source) =>
        new()
        {
            Kind = ModDependencyKind.Required,
            TargetKind = ModDependencyTargetKind.Mod,
            TargetModId = targetId,
            RawDeclaration = targetId,
            VersionRequirement = version,
            VersionConstraintKind = version is null
                ? ModDependencyVersionConstraintKind.Unknown
                : ModDependencyVersionConstraintKind.Range,
            Source = source,
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static ModDependencyDeclaration OptionalDeclaration(string targetId, string source) =>
        new()
        {
            Kind = ModDependencyKind.Optional,
            TargetKind = ModDependencyTargetKind.Mod,
            TargetModId = targetId,
            RawDeclaration = targetId,
            Source = source,
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static ModDependencyDeclaration LibraryDeclaration(string targetName, string source) =>
        new()
        {
            Kind = ModDependencyKind.Required,
            TargetKind = ModDependencyTargetKind.Library,
            TargetName = targetName,
            RawDeclaration = targetName,
            Source = source,
            Confidence = ModIdentityConfidence.Inferred
        };

    private static ModDependencyDeclaration PackageDeclaration(
        string targetId,
        string? version,
        string source) =>
        new()
        {
            Kind = ModDependencyKind.Required,
            TargetKind = ModDependencyTargetKind.Package,
            TargetPackageId = targetId,
            RawDeclaration = targetId,
            VersionRequirement = version,
            VersionConstraintKind = version is null
                ? ModDependencyVersionConstraintKind.Unknown
                : ModDependencyVersionConstraintKind.Range,
            Source = source,
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static ModDependencyDeclaration RelationDeclaration(
        ModDependencyKind kind,
        string targetId,
        string source) =>
        new()
        {
            Kind = kind,
            TargetKind = ModDependencyTargetKind.Mod,
            TargetModId = targetId,
            RawDeclaration = targetId,
            Source = source,
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static ModDependencyDeclaration LoaderVersionDeclaration(
        string requirement,
        string source) =>
        new()
        {
            Kind = ModDependencyKind.LoaderVersion,
            TargetKind = ModDependencyTargetKind.Loader,
            TargetValue = "BepInEx",
            RawDeclaration = requirement,
            VersionRequirement = requirement,
            VersionConstraintKind = ModDependencyVersionConstraintKind.Range,
            Source = source,
            Confidence = ModIdentityConfidence.Confirmed
        };

    private static async Task<ModIdentity> AnalyzeAsync(
        Game game,
        string archivePath,
        string extractedDirectory)
    {
        CreateZipFromDirectory(archivePath, extractedDirectory);
        return await ModIdentityAnalyzer.AnalyzeAsync(
            game,
            Guid.NewGuid(),
            archivePath,
            extractedDirectory);
    }

    private static Mod ToMod(Guid gameId, string name, ModIdentity identity) =>
        new()
        {
            Id = identity.RelayModId,
            GameId = gameId,
            Name = name,
            Identity = identity
        };

    private static void CreateZipFromDirectory(string archivePath, string directory)
    {
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(directory, file);
            archive.CreateEntryFromFile(file, relativePath);
        }
    }

    private static void CreateZip(string archivePath, params (string Entry, string Path)[] files)
    {
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        foreach (var (entry, path) in files)
            archive.CreateEntryFromFile(path, entry);
    }

    private static async Task<long> GetDeclarationRowIdAsync(string root, Guid modId)
    {
        await using var connection = new SqliteConnection(
            $"Data Source={new AppDataPaths(root).DatabasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT rowid
            FROM ModDependencyGraphDeclarations
            WHERE SourceModId = $sourceModId;
            """;
        command.Parameters.AddWithValue("$sourceModId", modId.ToString("D"));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"RelayGraphTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(path, recursive: true);
    }
}
