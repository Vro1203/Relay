using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Net;
using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Connect;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ConnectTests
{
    [Fact]
    public async Task ConnectLookup_PersistsApiFailureAndActualRequestCount()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Fixture Game", InstallPath = root };
            var mod = new Mod { GameId = game.Id, Name = "Fixture Mod" };
            var adapter = new SequenceConnectAdapter(ConnectPlatform.Thunderstore,
                new ConnectPlatformLookupResult
                {
                    Platform = ConnectPlatform.Thunderstore,
                    Status = ConnectPlatformOperationStatus.ConnectionFailed,
                    Diagnostic = "Controlled offline fixture."
                });
            var diagnostics = new DiagnosticsService(paths);
            var connect = new ConnectService(
                new EmptyGameRepository(),
                new SingleModRepository(mod),
                new TestConnectSourceRepository(),
                [adapter],
                diagnostics);

            var result = await connect.FindMatchesAsync(new ConnectDetectionInput
            {
                GameId = game.Id,
                GameName = game.Name,
                ModId = mod.Id,
                ModName = mod.Name
            });

            Assert.Equal(ConnectPlatformOperationStatus.ConnectionFailed, Assert.Single(result).Status);
            var finding = Assert.Single(await diagnostics.GetActiveEventsAsync());
            Assert.Equal(DiagnosticProblemKind.ApiFailure, finding.Kind);
            Assert.Equal(DiagnosticCauseConfidence.Unknown, finding.Confidence);
            var sample = Assert.Single(await diagnostics.GetRecentPerformanceAsync());
            Assert.Equal("CONNECT", sample.Operation);
            Assert.Equal(0, sample.ApiRequestCount);
            Assert.True(sample.DurationMilliseconds >= 0);
            Assert.True(sample.ProcessCpuMilliseconds >= 0);
            Assert.True(sample.WorkingSetBytes > 0);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false, false, "Other Game", true)]
    [InlineData(false, false, false, "Other Game", false)]
    [InlineData(true, true, false, "Other Game", false)]
    [InlineData(true, false, true, "Other Game", false)]
    [InlineData(true, false, false, "Fixture Game", false)]
    public async Task CachedWrongGameEvidenceIsFreshCompleteAndRequiresSameModSnapshot(
        bool complete, bool stale, bool partial, string supportedGame, bool expectedMismatch)
    {
        var game = new Game { Name = "Fixture Game", InstallPath = "fixture" };
        var mod = new Mod { GameId = game.Id, Name = "Fixture Mod" };
        var source = new ModConnectSource
        {
            GameId = game.Id, ModId = mod.Id, Platform = ConnectPlatform.Thunderstore,
            PlatformModId = "Team-Package", Status = ConnectSourceStatus.Potential,
            RecognitionMethod = ConnectRecognitionMethod.PlatformApi, LastVerifiedAt = DateTimeOffset.UtcNow,
            HasCompleteGameEvidence = complete, SupportedGameNames = [supportedGame]
        };
        var adapter = new SequenceConnectAdapter(ConnectPlatform.Thunderstore,
            Succeeded(ConnectPlatform.Thunderstore, source) with { IsStale = stale, IsPartial = partial });
        var connect = new ConnectService(new EmptyGameRepository(), new SingleModRepository(mod),
            new TestConnectSourceRepository(), [adapter]);
        var input = new ConnectDetectionInput
        {
            GameId = game.Id, ModId = mod.Id, GameName = game.Name, ModName = mod.Name
        };

        await connect.FindMatchesAsync(input);
        Assert.Equal(expectedMismatch, await connect.GetCachedMismatchAsync(game, mod) is not null);
        Assert.Null(await connect.GetCachedMismatchAsync(game with { Name = "Changed" }, mod));
        Assert.Null(await connect.GetCachedMismatchAsync(game, mod with { Name = "Changed" }));
        Assert.Equal(1, adapter.CallCount);
    }

    [Fact]
    public async Task ConfirmedSourceMismatchIsCachedAfterDetectionAndSourceRefresh()
    {
        var game = new Game { Name = "Fixture Game", InstallPath = "fixture" };
        var mod = new Mod { GameId = game.Id, Name = "Fixture Mod" };
        var source = new ModConnectSource
        {
            GameId = game.Id, ModId = mod.Id, Platform = ConnectPlatform.Thunderstore,
            PlatformModId = "Team-Package", Status = ConnectSourceStatus.Confirmed,
            RecognitionMethod = ConnectRecognitionMethod.PlatformApi, LastVerifiedAt = DateTimeOffset.UtcNow,
            HasCompleteGameEvidence = true, SupportedGameNames = ["Other Game"]
        };
        var repository = new TestConnectSourceRepository();
        var adapter = new SequenceConnectAdapter(ConnectPlatform.Thunderstore,
            Succeeded(ConnectPlatform.Thunderstore, source));
        var connect = new ConnectService(new EmptyGameRepository(), new SingleModRepository(mod),
            repository, [adapter]);
        var input = new ConnectDetectionInput
        {
            GameId = game.Id, ModId = mod.Id, GameName = game.Name, ModName = mod.Name
        };

        await connect.FindMatchesAsync(input);
        Assert.NotNull(await connect.GetCachedMismatchAsync(game, mod));

        await connect.RefreshSourceAsync(input with { ExistingSource = source });
        Assert.NotNull(await connect.GetCachedMismatchAsync(game, mod));
        Assert.Null(await connect.GetCachedMismatchAsync(game with { Name = "Other Game" }, mod));
    }

    [Fact]
    public async Task OldVerificationDoesNotHideWrongGameNotifications()
    {
        var game = new Game { Name = "Fixture Game", InstallPath = "fixture" };
        var mod = new Mod { GameId = game.Id, Name = "Fixture Mod" };
        var source = new ModConnectSource
        {
            GameId = game.Id, ModId = mod.Id, Platform = ConnectPlatform.Thunderstore,
            PlatformModId = "Team-Package", Status = ConnectSourceStatus.Potential,
            RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
            LastVerifiedAt = DateTimeOffset.UtcNow.AddHours(-1),
            HasCompleteGameEvidence = true, SupportedGameNames = ["Other Game"]
        };
        var adapter = new SequenceConnectAdapter(ConnectPlatform.Thunderstore,
            Succeeded(ConnectPlatform.Thunderstore, source));
        var connect = new ConnectService(new EmptyGameRepository(), new SingleModRepository(mod),
            new TestConnectSourceRepository(), [adapter]);
        await connect.FindMatchesAsync(new ConnectDetectionInput
        {
            GameId = game.Id, ModId = mod.Id, GameName = game.Name, ModName = mod.Name
        });

        Assert.Null(await connect.GetCachedMismatchAsync(game, mod));
    }

    [Fact]
    public async Task ConflictingConfirmedSourceDoesNotHideWrongGameNotifications()
    {
        var game = new Game { Name = "Fixture Game", InstallPath = "fixture" };
        var mod = new Mod { GameId = game.Id, Name = "Fixture Mod" };
        var existing = new ModConnectSource
        {
            GameId = game.Id, ModId = mod.Id, Platform = ConnectPlatform.NexusMods,
            PlatformModId = "42", Status = ConnectSourceStatus.Confirmed
        };
        var other = new ModConnectSource
        {
            GameId = game.Id, ModId = mod.Id, Platform = ConnectPlatform.Thunderstore,
            PlatformModId = "Team-Package", Status = ConnectSourceStatus.Potential,
            RecognitionMethod = ConnectRecognitionMethod.PlatformApi, LastVerifiedAt = DateTimeOffset.UtcNow,
            HasCompleteGameEvidence = true, SupportedGameNames = ["Other Game"]
        };
        var repository = new TestConnectSourceRepository();
        await repository.SaveVerifiedSourceAsync(existing);
        var connect = new ConnectService(new EmptyGameRepository(), new SingleModRepository(mod),
            repository, [new SequenceConnectAdapter(ConnectPlatform.Thunderstore,
                Succeeded(ConnectPlatform.Thunderstore, other))]);
        await connect.FindMatchesAsync(new ConnectDetectionInput
        {
            GameId = game.Id, ModId = mod.Id, GameName = game.Name, ModName = mod.Name,
            ExistingSource = existing
        });

        Assert.Null(await connect.GetCachedMismatchAsync(game, mod));
    }

    [Theory]
    [InlineData("First Game", true, true, false, true)]
    [InlineData("Second Game", true, false, true, true)]
    [InlineData("Custom unknown game", true, false, false, true)]
    [InlineData("First Game", false, false, false, true)]
    [InlineData("First Game", true, true, false, false)]
    [InlineData("Second Game", true, false, true, false)]
    [InlineData("First Game", false, false, false, false)]
    public async Task ThunderstoreVerifiesArchiveManifestAndOfficialGamesInsteadOfGuessingByName(
        string selectedGame, bool matchingManifest, bool confirmed, bool mismatch, bool hasProjectWebsite)
    {
        var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/experimental/package/Team/Package/")
                return Task.FromResult(JsonResponse("""
                    {"namespace":"Team","name":"Package","owner":"Team",
                     "package_url":"https://thunderstore.io/package/Team/Package/",
                     "latest":{"namespace":"Team","name":"Package","version_number":"1.0.0",
                       "website_url":"https://github.com/Team/Project","dependencies":["Other-Library-2.0.0"],
                       "date_created":"2025-01-01T00:00:00Z","changelog":"Release"},
                     "community_listings":[{"community":"first"}]}
                    """.Replace("https://github.com/Team/Project",
                        hasProjectWebsite ? "https://github.com/Team/Project" : string.Empty, StringComparison.Ordinal)));
            if (path == "/api/experimental/community/")
                return Task.FromResult(JsonResponse("""
                    {"results":[{"identifier":"first","name":"First Game"},{"identifier":"second","name":"Second Game"}]}
                    """));
            throw new InvalidOperationException($"Unexpected request: {path}");
        });
        using var http = new HttpClient(handler);
        var adapter = new ThunderstoreConnectAdapter(new ConnectApiClient(http), new TestCredentialProvider());
        var modId = Guid.NewGuid();
        var gameId = Guid.NewGuid();
        var identity = CreateIdentity(modId, gameId, "Package", "Package", "1.0.0",
            "manifest.json (Thunderstore)", hasProjectWebsite ? "https://github.com/Team/Project" : null) with
        {
            DependencyAnalysis = new ModDependencyAnalysis
            {
                Status = ModDependencyAnalysisStatus.Succeeded,
                Declarations =
                [
                    new ModDependencyDeclaration
                    {
                        Kind = ModDependencyKind.Required,
                        TargetKind = ModDependencyTargetKind.Package,
                        TargetPackageId = "Other-Library",
                        TargetVersion = "2.0.0",
                        RawDeclaration = matchingManifest ? "Other-Library-2.0.0" : "Different-Library-2.0.0",
                        Source = "manifest.json",
                        Confidence = ModIdentityConfidence.Confirmed
                    }
                ]
            }
        };
        var result = await adapter.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = modId, GameId = gameId, GameName = selectedGame, ModName = "Display name is not evidence",
            ArchiveFileName = "Team-Package-1.0.0.zip", Identity = identity
        });
        if (!matchingManifest)
        {
            Assert.Equal(ConnectPlatformOperationStatus.InsufficientEvidence, result.Status);
            Assert.Empty(result.Sources);
            return;
        }
        var source = Assert.Single(result.Sources);
        Assert.Equal(confirmed, source.Status == ConnectSourceStatus.Confirmed);
        Assert.Equal(mismatch, ConnectGameCompatibility.IsConfirmedMismatch(source, selectedGame));
        Assert.Equal(new[] { "First Game" }, source.SupportedGameNames);
        Assert.Contains(source.Evidence, evidence => evidence.Kind == "ThunderstoreArchiveManifest");
    }

    [Fact]
    public async Task RepositoryKeepsThunderstoreManifestPotentialUntilApiVerification()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Connect Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var modId = Guid.NewGuid();
            var repository = new SqliteModRepository(paths);
            var identity = CreateIdentity(
                modId,
                game.Id,
                "ExampleTeam-ExampleMod",
                "ExampleMod",
                "1.0.0",
                "manifest.json (Thunderstore)",
                "https://thunderstore.io/c/example-game/p/ExampleTeam/ExampleMod/");
            var mod = new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "ExampleMod",
                Identity = identity
            };

            await repository.UpsertAsync(mod);

            var source = Assert.IsType<ModConnectSource>(await repository.GetAsync(game.Id, modId));
            Assert.Equal(ConnectPlatform.Thunderstore, source.Platform);
            Assert.Equal(ConnectSourceStatus.Potential, source.Status);
            Assert.Equal(ConnectRecognitionMethod.PlatformManifest, source.RecognitionMethod);
            Assert.Equal("example-game", source.PlatformGameId);
            Assert.Equal("ExampleTeam-ExampleMod", source.PlatformModId);
            Assert.Equal("ExampleTeam-ExampleMod", source.PackageId);
            Assert.Equal("1.0.0", source.InstalledVersion);
            Assert.Equal(identity.SourceOrigin, source.ModPageUrl);
            Assert.Contains(source.Evidence, evidence => evidence.Kind == "PlatformPackageId");
            Assert.Null(source.DownloadedFileId);
            Assert.Null(source.LastVerifiedAt);

            Assert.True(await repository.SaveVerifiedSourceAsync(source with
            {
                Status = ConnectSourceStatus.Confirmed,
                RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
                Description = "Official package description",
                LastUpdatedAt = DateTimeOffset.UtcNow,
                LatestChangelog = "Release notes",
                Files =
                [
                    new ConnectRemoteFile
                    {
                        Id = "file-1",
                        Name = "ExampleMod-1.0.0.zip",
                        Version = "1.0.0",
                        Size = 128
                    }
                ],
                AvailableVersions =
                [
                    new ConnectRemoteVersion
                    {
                        Version = "1.0.0",
                        FileId = "file-1",
                        Dependencies = ["Team-Dependency"]
                    }
                ],
                Dependencies = ["Team-Dependency"],
                SupportedGameNames = ["Example Game"],
                HasCompleteGameEvidence = true,
                LastVerifiedAt = DateTimeOffset.UtcNow
            }));

            await repository.UpsertAsync(mod with
            {
                Version = "2.0.0",
                Identity = identity with { Version = "2.0.0" }
            });
            var updated = Assert.IsType<ModConnectSource>(await repository.GetAsync(game.Id, modId));
            Assert.Equal("2.0.0", updated.InstalledVersion);
            Assert.Equal(ConnectRecognitionMethod.PlatformApi, updated.RecognitionMethod);
            Assert.Equal("Official package description", updated.Description);
            Assert.Equal("Release notes", updated.LatestChangelog);
            Assert.Equal("file-1", Assert.Single(updated.Files).Id);
            Assert.Equal("Team-Dependency", Assert.Single(updated.Dependencies));
            Assert.Equal("Team-Dependency", Assert.Single(Assert.Single(updated.AvailableVersions).Dependencies));

            var afterRestart = Assert.IsType<ModConnectSource>(
                await new SqliteModRepository(new AppDataPaths(root)).GetAsync(game.Id, modId));
            Assert.Equal(updated.InstalledVersion, afterRestart.InstalledVersion);
            Assert.Equal(updated.Platform, afterRestart.Platform);
            Assert.Equal(updated.PackageId, afterRestart.PackageId);
            Assert.Equal(updated.Evidence, afterRestart.Evidence);
            Assert.Equal(updated.Files, afterRestart.Files);
            Assert.Equal(
                JsonSerializer.Serialize(updated.AvailableVersions),
                JsonSerializer.Serialize(afterRestart.AvailableVersions));
            Assert.Equal(updated.Description, afterRestart.Description);
            Assert.Equal(new[] { "Example Game" }, afterRestart.SupportedGameNames);
            Assert.True(afterRestart.HasCompleteGameEvidence);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepositoryKeepsSameNamedModsSeparateAndScopesSourcesByGame()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var gameOne = new Game { Name = "First Game", InstallPath = Path.Combine(root, "first") };
            var gameTwo = new Game { Name = "Second Game", InstallPath = Path.Combine(root, "second") };
            Directory.CreateDirectory(gameOne.InstallPath);
            Directory.CreateDirectory(gameTwo.InstallPath);
            var games = new SqliteGameRepository(paths);
            await games.UpsertAsync(gameOne);
            await games.UpsertAsync(gameTwo);
            var firstId = Guid.NewGuid();
            var secondId = Guid.NewGuid();
            var thirdId = Guid.NewGuid();
            var repository = new SqliteModRepository(paths);

            await repository.UpsertAsync(new Mod
            {
                Id = firstId,
                GameId = gameOne.Id,
                Name = "Twin",
                Identity = CreateIdentity(
                    firstId,
                    gameOne.Id,
                    "Team-Twin",
                    "Twin",
                    "1.0",
                    "manifest.json (Thunderstore)",
                    null)
            });
            await repository.UpsertAsync(new Mod
            {
                Id = secondId,
                GameId = gameOne.Id,
                Name = "Twin",
                Identity = CreateIdentity(
                    secondId,
                    gameOne.Id,
                    "DifferentPublisher.Twin",
                    "Twin",
                    "9.0",
                    "manifest.json (Godot)",
                    null)
            });
            await repository.UpsertAsync(new Mod
            {
                Id = thirdId,
                GameId = gameTwo.Id,
                Name = "Twin"
            });

            var first = Assert.IsType<ModConnectSource>(await repository.GetAsync(gameOne.Id, firstId));
            var second = Assert.IsType<ModConnectSource>(await repository.GetAsync(gameOne.Id, secondId));
            Assert.Equal(ConnectSourceStatus.Potential, first.Status);
            Assert.Equal("Team-Twin", first.PackageId);
            Assert.Equal(ConnectPlatform.Unknown, second.Platform);
            Assert.Equal(ConnectSourceStatus.Unknown, second.Status);
            Assert.Contains(second.Evidence, evidence => evidence.Value == "DifferentPublisher.Twin");
            Assert.Null(await repository.GetAsync(gameTwo.Id, firstId));
            Assert.Equal(new[] { firstId, secondId }.OrderBy(id => id), (await repository.GetSourcesByGameAsync(gameOne.Id))
                .Select(source => source.ModId)
                .OrderBy(id => id));
            Assert.Equal(thirdId, Assert.Single(await repository.GetSourcesByGameAsync(gameTwo.Id)).ModId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EmbeddedNexusUrlRemainsPotentialUntilVerified()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Nexus Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var modId = Guid.NewGuid();
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "Nexus candidate",
                Identity = CreateIdentity(
                    modId,
                    game.Id,
                    "UnverifiedId",
                    "Nexus candidate",
                    "1.0",
                    "local metadata",
                    "https://www.nexusmods.com/skyrim/mods/12345")
            });

            var source = Assert.IsType<ModConnectSource>(await repository.GetAsync(game.Id, modId));
            Assert.Equal(ConnectPlatform.NexusMods, source.Platform);
            Assert.Equal(ConnectSourceStatus.Potential, source.Status);
            Assert.Equal(ConnectRecognitionMethod.EmbeddedPlatformUrl, source.RecognitionMethod);
            Assert.Equal("skyrim", source.PlatformGameId);
            Assert.Equal("12345", source.PlatformModId);
            Assert.Null(source.LastVerifiedAt);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ManualSourceSurvivesIdentityUpdatesWithoutStoringVerificationOrCredentials()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Manual Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var modId = Guid.NewGuid();
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "Local name",
                Version = "1.0"
            });
            var manual = new ModConnectSource
            {
                ModId = modId,
                GameId = game.Id,
                Platform = ConnectPlatform.NexusMods,
                PlatformGameId = "skyrim",
                PlatformModId = "321",
                Name = "Known Nexus mod",
                InstalledVersion = "1.0",
                ModPageUrl = "https://www.nexusmods.com/skyrim/mods/321",
                Status = ConnectSourceStatus.Manual,
                RecognitionMethod = ConnectRecognitionMethod.Manual
            };

            await repository.SetManualSourceAsync(manual);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                repository.SetManualSourceAsync(manual with { GameId = Guid.NewGuid() }));
            Assert.False(await repository.SaveVerifiedSourceAsync(manual with
            {
                Status = ConnectSourceStatus.Confirmed,
                RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
                LastVerifiedAt = DateTimeOffset.UtcNow,
                Description = "API metadata"
            }));
            await repository.UpsertAsync(new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "Local name",
                Version = "2.0",
                Identity = CreateIdentity(
                    modId,
                    game.Id,
                    "Team-New",
                    "New identity",
                    "2.0",
                    "manifest.json (Thunderstore)",
                    null)
            });

            var saved = Assert.IsType<ModConnectSource>(await repository.GetAsync(game.Id, modId));
            Assert.Equal(ConnectSourceStatus.Manual, saved.Status);
            Assert.Equal(ConnectPlatform.NexusMods, saved.Platform);
            Assert.Equal("321", saved.PlatformModId);
            Assert.Equal("Known Nexus mod", saved.Name);
            Assert.Equal("2.0", saved.InstalledVersion);
            Assert.Null(saved.LastVerifiedAt);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ManualUrlOnlyNexusSourceIsNormalizedToPlatformIds()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Manual URL Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var modId = Guid.NewGuid();
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "URL-only mod"
            });

            await repository.SetManualSourceAsync(new ModConnectSource
            {
                ModId = modId,
                GameId = game.Id,
                Platform = ConnectPlatform.NexusMods,
                Name = "URL-only mod",
                ModPageUrl = "https://www.nexusmods.com/games/skyrimspecialedition/mods/321",
                Status = ConnectSourceStatus.Manual,
                RecognitionMethod = ConnectRecognitionMethod.Manual
            });

            var saved = await repository.GetAsync(game.Id, modId);
            Assert.NotNull(saved);
            Assert.Equal("skyrimspecialedition", saved!.PlatformGameId);
            Assert.Equal("321", saved.PlatformModId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepositoryDoesNotReplaceDifferentConfirmedPlatformSource()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mod = new Mod { GameId = game.Id, Name = "Same display name" };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);

            var nexus = CreateConfirmedSource(
                mod.Id,
                game.Id,
                ConnectPlatform.NexusMods,
                "1704",
                "123");
            var thunderstore = CreateConfirmedSource(
                mod.Id,
                game.Id,
                ConnectPlatform.Thunderstore,
                "valheim",
                "Team-Package",
                "Team-Package");

            Assert.True(await repository.SaveVerifiedSourceAsync(nexus));
            Assert.False(await repository.SaveVerifiedSourceAsync(thunderstore));
            Assert.Equal(
                ConnectPlatform.NexusMods,
                (await repository.GetAsync(game.Id, mod.Id))?.Platform);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyDatabaseMigrationCreatesUnknownSourceWithoutChangingModId()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            var gameId = Guid.NewGuid();
            var modId = Guid.NewGuid();
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE Games (Id TEXT NOT NULL PRIMARY KEY);
                    CREATE TABLE Mods (
                        Id TEXT NOT NULL PRIMARY KEY,
                        GameId TEXT NOT NULL,
                        Name TEXT NOT NULL,
                        Version TEXT NULL,
                        ArchivePath TEXT NULL,
                        AddedAt TEXT NOT NULL,
                        FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
                    );
                    INSERT INTO Games (Id) VALUES ($gameId);
                    INSERT INTO Mods (Id, GameId, Name, Version, ArchivePath, AddedAt)
                    VALUES ($modId, $gameId, 'Legacy Twin', '3.0', NULL, $addedAt);
                    """;
                command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
                command.Parameters.AddWithValue("$modId", modId.ToString("D"));
                command.Parameters.AddWithValue("$addedAt", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            var initializer = new SqliteDatabaseInitializer(paths);
            await initializer.InitializeAsync();
            await initializer.InitializeAsync();

            var migrated = Assert.IsType<ModConnectSource>(
                await new SqliteModRepository(paths).GetAsync(gameId, modId));
            Assert.Equal(modId, migrated.ModId);
            Assert.Equal(gameId, migrated.GameId);
            Assert.Equal(ConnectPlatform.Unknown, migrated.Platform);
            Assert.Equal(ConnectSourceStatus.Unknown, migrated.Status);
            Assert.Equal("3.0", migrated.InstalledVersion);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MigrationAddsConnectMetadataColumnsToExistingDatabase()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            paths.EnsureDirectories();
            var gameId = Guid.NewGuid();
            var modId = Guid.NewGuid();
            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE Games (Id TEXT NOT NULL PRIMARY KEY);
                    CREATE TABLE Mods (
                        Id TEXT NOT NULL PRIMARY KEY,
                        GameId TEXT NOT NULL,
                        Name TEXT NOT NULL,
                        Version TEXT NULL,
                        ArchivePath TEXT NULL,
                        AddedAt TEXT NOT NULL
                    );
                    CREATE TABLE ModConnectSources (
                        ModId TEXT NOT NULL PRIMARY KEY,
                        GameId TEXT NOT NULL,
                        Platform TEXT NOT NULL,
                        PlatformGameId TEXT NULL,
                        PlatformModId TEXT NULL,
                        PackageId TEXT NULL,
                        Name TEXT NULL,
                        Author TEXT NULL,
                        InstalledVersion TEXT NULL,
                        ModPageUrl TEXT NULL,
                        DownloadedFileId TEXT NULL,
                        RecognitionMethod TEXT NOT NULL,
                        Status TEXT NOT NULL,
                        EvidenceJson TEXT NOT NULL,
                        LastVerifiedAt TEXT NULL
                    );
                    INSERT INTO Games (Id) VALUES ($gameId);
                    INSERT INTO Mods (Id, GameId, Name, Version, AddedAt)
                    VALUES ($modId, $gameId, 'Old mod', '1.0', $addedAt);
                    INSERT INTO ModConnectSources (
                        ModId, GameId, Platform, RecognitionMethod, Status, EvidenceJson)
                    VALUES ($modId, $gameId, 'Unknown', 'Unknown', 'Unknown', '[]');
                    """;
                command.Parameters.AddWithValue("$gameId", gameId.ToString("D"));
                command.Parameters.AddWithValue("$modId", modId.ToString("D"));
                command.Parameters.AddWithValue("$addedAt", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            var initializer = new SqliteDatabaseInitializer(paths);
            await initializer.InitializeAsync();
            await initializer.InitializeAsync();

            var source = Assert.IsType<ModConnectSource>(
                await new SqliteModRepository(paths).GetAsync(gameId, modId));
            Assert.Null(source.Description);
            Assert.Empty(source.Files);
            Assert.Empty(source.AvailableVersions);
            Assert.Empty(source.Dependencies);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PlatformAdaptersAreIsolatedAndDoNotMakeNetworkRequests()
    {
        var handler = new DelegateHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No adapter should make a request without platform identifiers."));
        using var httpClient = new HttpClient(handler);
        var client = new ConnectApiClient(httpClient);
        var credentials = new TestCredentialProvider();
        var adapters = new IConnectPlatformAdapter[]
        {
            new NexusModsConnectAdapter(client, credentials),
            new ThunderstoreConnectAdapter(client, credentials),
            new ModIoConnectAdapter(client, credentials)
        };
        var input = new ConnectDetectionInput
        {
            ModId = Guid.NewGuid(),
            GameId = Guid.NewGuid(),
            GameName = "Adapter fixture",
            ModName = "Name is not a match"
        };

        var results = await Task.WhenAll(adapters.Select(adapter =>
            adapter.FindMatchesAsync(input)));

        Assert.Equal(
            new[] { ConnectPlatform.NexusMods, ConnectPlatform.Thunderstore, ConnectPlatform.ModIo },
            results.Select(result => result.Platform).OrderBy(platform => platform));
        Assert.All(results, result =>
        {
            Assert.Equal(ConnectPlatformOperationStatus.InsufficientEvidence, result.Status);
            Assert.Empty(result.Sources);
        });
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task NexusAdapterConfirmsArchiveHashOnlyForExactGameAndFileVersion()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "renamed-by-user.zip");
            await File.WriteAllBytesAsync(archivePath, Encoding.UTF8.GetBytes("original package bytes"));
            var md5 = Convert.ToHexString(MD5.HashData(await File.ReadAllBytesAsync(archivePath)))
                .ToLowerInvariant();
            string? fileHashQueryBody = null;
            string? capturedApplicationName = null;
            string? capturedApplicationVersion = null;
            bool apiKeyHeaderPresent = false;
            var responseBody = $$"""
                {
                  "data": {
                    "fileHash": [{
                      "gameId": 1,
                      "modFileId": 9,
                      "fileName": "Original.zip",
                      "fileSize": 21,
                      "md5": "{{md5}}",
                      "modFile": {
                        "fileId": 9,
                        "modId": 77,
                        "name": "Original.zip",
                        "version": "1.2.0",
                        "date": 1700000000,
                        "changelogText": ["Fixes"],
                        "mod": {
                          "id": 77,
                          "name": "Verified Mod",
                          "author": "Author",
                          "description": "Description",
                          "version": "1.2.0",
                          "updatedAt": "2024-01-01T00:00:00Z",
                          "game": {
                            "id": 1,
                            "name": "Game",
                            "domainName": "skyrim"
                          }
                        }
                      }
                    }]
                  }
                }
                """;
            var handler = new DelegateHttpMessageHandler(async (request, _) =>
            {
                var requestBody = await request.Content!.ReadAsStringAsync();
                if (requestBody.Contains("fileHash(", StringComparison.Ordinal))
                    fileHashQueryBody = requestBody;
                capturedApplicationName = request.Headers.GetValues("Application-Name").Single();
                capturedApplicationVersion = request.Headers.GetValues("Application-Version").Single();
                apiKeyHeaderPresent = request.Headers.Contains("apikey");
                return requestBody.Contains("fileHash(", StringComparison.Ordinal)
                    ? JsonResponse(responseBody)
                    : JsonResponse("""
                        {
                          "data": {
                            "mod": {
                              "id": 77,
                              "name": "Verified Mod",
                              "author": "Author",
                              "description": "Description",
                              "version": "1.2.0",
                              "updatedAt": "2024-01-01T00:00:00Z",
                              "game": {"id": 1, "name": "Game", "domainName": "skyrim"}
                            },
                            "modFiles": [{
                              "fileId": 9,
                              "name": "Original.zip",
                              "version": "1.2.0",
                              "date": 1700000000,
                              "changelogText": ["Fixes"]
                            }]
                          }
                        }
                        """);
            });
            using var httpClient = new HttpClient(handler);
            var adapter = new NexusModsConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider());
            var input = new ConnectDetectionInput
            {
                ModId = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                GameName = "Game",
                ModName = "Different display name",
                ArchivePath = archivePath
            };

            var result = await adapter.FindMatchesAsync(input);

            var source = Assert.Single(result.Sources);
            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Equal(ConnectSourceStatus.Confirmed, source.Status);
            Assert.Equal("77", source.PlatformModId);
            Assert.Equal("9", source.DownloadedFileId);
            Assert.Equal("1.2.0", source.InstalledVersion);
            Assert.Equal(md5, Assert.Single(source.Files).Md5);
            Assert.Contains(source.Evidence, evidence => evidence.Kind == "NexusOriginalArchiveMd5");
            Assert.Equal("Relay", capturedApplicationName);
            Assert.Equal(RelayApplicationInfo.Version, capturedApplicationVersion);
            Assert.False(apiKeyHeaderPresent);
            Assert.Contains("fileHash", fileHashQueryBody);
            Assert.Contains(md5, fileHashQueryBody);
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NexusDoesNotConfirmHashMatchForAnotherGame()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archivePath, "original bytes");
            var md5 = Convert.ToHexString(MD5.HashData(await File.ReadAllBytesAsync(archivePath)))
                .ToLowerInvariant();
            var handler = new DelegateHttpMessageHandler(async (request, _) =>
            {
                var body = await request.Content!.ReadAsStringAsync();
                if (body.Contains("fileHash(", StringComparison.Ordinal))
                {
                    return JsonResponse($$"""
                        {
                          "data": {
                            "fileHash": [{
                              "md5": "{{md5}}",
                              "gameId": 10,
                              "modFileId": 20,
                              "modFile": {
                                "fileId": 20,
                                "modId": 30,
                                "version": "1.0",
                                "mod": {
                                  "id": 30,
                                  "name": "Same name",
                                  "game": {"id": 10, "name": "Other game", "domainName": "other-game"}
                                }
                              }
                            }]
                          }
                        }
                        """);
                }
                return JsonResponse("""
                    {"data":{"mod":{"id":30,"name":"Same name","game":{"id":10,"name":"Other game","domainName":"other-game"}},"modFiles":[{"fileId":20,"version":"1.0"}]}}
                    """);
            });
            using var httpClient = new HttpClient(handler);
            var adapter = new NexusModsConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider());

            var result = await adapter.FindMatchesAsync(new ConnectDetectionInput
            {
                ModId = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                GameName = "Local game",
                ModName = "Same name",
                ArchivePath = archivePath
            });

            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Equal(ConnectSourceStatus.Potential, Assert.Single(result.Sources).Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NexusDoesNotMatchRepackedArchiveWithDifferentMd5()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "repacked.zip");
            await File.WriteAllTextAsync(archivePath, "repacked bytes");
            var handler = new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse("""{"data":{"fileHash":[]}}""")));
            using var httpClient = new HttpClient(handler);
            var adapter = new NexusModsConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider());

            var result = await adapter.FindMatchesAsync(new ConnectDetectionInput
            {
                ModId = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                GameName = "Game",
                ModName = "Same name",
                ArchivePath = archivePath
            });

            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Empty(result.Sources);
            Assert.Contains("nie znalazł", result.Diagnostic);
            Assert.Equal(1, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NexusDoesNotConfirmOneOfSeveralSameNameHashMatches()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "same-name-mod.zip");
            await File.WriteAllTextAsync(archivePath, "archive bytes");
            var md5 = Convert.ToHexString(MD5.HashData(await File.ReadAllBytesAsync(archivePath)))
                .ToLowerInvariant();
            var handler = new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse($$"""
                    {
                      "data": {
                        "fileHashes": [
                          {
                            "md5": "{{md5}}",
                            "gameId": "1",
                            "modFileId": "50",
                            "modFile": {
                              "modId": "30",
                              "fileId": "50",
                              "version": "1.0.0",
                              "mod": {
                                "id": "30",
                                "name": "Common name",
                                "game": {"id": "1", "name": "Target Game", "domainName": "target"}
                              }
                            }
                          },
                          {
                            "md5": "{{md5}}",
                            "gameId": "1",
                            "modFileId": "51",
                            "modFile": {
                              "modId": "30",
                              "fileId": "51",
                              "version": "2.0.0",
                              "mod": {
                                "id": "30",
                                "name": "Common name",
                                "game": {"id": "1", "name": "Target Game", "domainName": "target"}
                              }
                            }
                          },
                          {
                            "md5": "{{md5}}",
                            "gameId": "1",
                            "modFileId": "60",
                            "modFile": {
                              "modId": "31",
                              "fileId": "60",
                              "version": "1.0.0",
                              "mod": {
                                "id": "31",
                                "name": "Common name",
                                "game": {"id": "1", "name": "Target Game", "domainName": "target"}
                              }
                            }
                          }
                        ]
                      }
                    }
                    """)));
            using var httpClient = new HttpClient(handler);
            var adapter = new NexusModsConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider());
            var input = new ConnectDetectionInput
            {
                ModId = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                GameName = "Target Game",
                ModName = "Common name",
                ArchivePath = archivePath
            };

            var result = Assert.Single(await adapter.FindMatchesAsync([input]));

            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Equal(2, result.Sources.Count);
            Assert.All(result.Sources, source =>
                Assert.Equal(ConnectSourceStatus.Potential, source.Status));
            Assert.Equal(2, result.Sources.Select(source => source.PlatformModId).Distinct().Count());
            var multiVersionMod = Assert.Single(result.Sources, source => source.PlatformModId == "30");
            Assert.Equal(2, multiVersionMod.AvailableVersions.Count);
            Assert.Null(multiVersionMod.DownloadedFileId);
            Assert.Equal(1, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NexusBatchUsesFileHashesForExactArchiveDigests()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archives = new[]
            {
                Path.Combine(root, "one.zip"),
                Path.Combine(root, "two.zip")
            };
            await File.WriteAllTextAsync(archives[0], "one");
            await File.WriteAllTextAsync(archives[1], "two");
            var hashes = archives.Select(path =>
                Convert.ToHexString(MD5.HashData(File.ReadAllBytes(path))).ToLowerInvariant()).ToArray();
            var handler = new DelegateHttpMessageHandler(async (request, _) =>
            {
                var body = await request.Content!.ReadAsStringAsync();
                Assert.Contains("fileHashes", body);
                Assert.Contains(hashes[0], body);
                Assert.Contains(hashes[1], body);
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        fileHashes = hashes.Select((hash, index) => new
                        {
                            md5 = hash,
                            gameId = 1,
                            modFileId = index + 10,
                            modFile = new
                            {
                                fileId = index + 10,
                                modId = index + 20,
                                name = "matched.zip",
                                version = "1.0",
                                mod = new
                                {
                                    id = index + 20,
                                    name = "Remote package",
                                    game = new { id = 1, domainName = "skyrim" }
                                }
                            }
                        })
                    }
                }));
            });
            using var httpClient = new HttpClient(handler);
            var adapter = new NexusModsConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider());
            var inputs = archives.Select((path, index) => new ConnectDetectionInput
            {
                ModId = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                GameName = "Game",
                ModName = $"Different {index}",
                ArchivePath = path
            }).ToArray();

            var results = await adapter.FindMatchesAsync(inputs);

            Assert.Equal(1, handler.RequestCount);
            Assert.All(results, result =>
            {
                Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
                Assert.Equal(ConnectSourceStatus.Potential, Assert.Single(result.Sources).Status);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NexusUnknownModIdentifierIsReportedAsNotFound()
    {
        var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse("""
                {
                  "errors": [{
                    "message": "Mod not found",
                    "extensions": {"code": "NOT_FOUND"}
                  }],
                  "data": null
                }
                """)));
        using var httpClient = new HttpClient(handler);
        var adapter = new NexusModsConnectAdapter(
            new ConnectApiClient(httpClient),
            new TestCredentialProvider());
        var modId = Guid.NewGuid();
        var gameId = Guid.NewGuid();
        var result = await adapter.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Local",
            ModName = "No matching name",
            ExistingSource = new ModConnectSource
            {
                ModId = modId,
                GameId = gameId,
                Platform = ConnectPlatform.NexusMods,
                PlatformGameId = "1704",
                PlatformModId = "0"
            }
        });

        Assert.Equal(ConnectPlatformOperationStatus.NotFound, result.Status);
        Assert.Empty(result.Sources);
    }

    [Fact]
    public async Task NexusDoesNotConfirmKnownIdsForAPlatformGameThatDoesNotMatchTheSelectedGame()
    {
        var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse("""
                {
                  "data": {
                    "mod": {
                      "id": 30,
                      "name": "Mod",
                      "game": {"id": 10, "name": "Different game", "domainName": "different-game"}
                    },
                    "modFiles": [{"fileId": 20, "version": "1.0.0"}]
                  }
                }
                """)));
        using var httpClient = new HttpClient(handler);
        var adapter = new NexusModsConnectAdapter(
            new ConnectApiClient(httpClient),
            new TestCredentialProvider());
        var modId = Guid.NewGuid();
        var gameId = Guid.NewGuid();

        var result = await adapter.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Selected game",
            ModName = "Mod",
            Identity = CreateIdentity(modId, gameId, "local-id", "Mod", "1.0.0", "local metadata", null),
            ExistingSource = new ModConnectSource
            {
                ModId = modId,
                GameId = gameId,
                Platform = ConnectPlatform.NexusMods,
                PlatformGameId = "10",
                PlatformModId = "30",
                Status = ConnectSourceStatus.Potential
            }
        });

        Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
        Assert.Equal(ConnectSourceStatus.Potential, Assert.Single(result.Sources).Status);
    }

    [Fact]
    public async Task ThunderstoreUsesExactPackageAndCommunityAndReturnsAvailableVersions()
    {
        var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/experimental/community/")
                return Task.FromResult(JsonResponse("""{"results":[{"identifier":"example","name":"Local game"}]}"""));
            if (path == "/api/experimental/package/Team/Package/")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "namespace": "Team",
                      "name": "Package",
                      "owner": "Team Author",
                      "package_url": "https://thunderstore.io/package/Team/Package/",
                      "date_updated": "2025-01-01T00:00:00Z",
                      "latest": {
                        "version_number": "2.0.0",
                        "description": "Package description",
                        "changelog": "New release",
                        "dependencies": ["Team-Dependency"],
                        "date_created": "2025-01-01T00:00:00Z"
                      },
                      "community_listings": [{"community": "example"}]
                    }
                    """));
            }
            if (path == "/api/experimental/package/Team/Package/2.0.0/")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "namespace": "Team",
                      "name": "Package",
                      "version_number": "2.0.0",
                      "description": "Package description",
                      "date_created": "2025-01-01T00:00:00Z",
                      "dependencies": ["Team-Dependency"]
                    }
                    """));
            }
            if (path == "/api/experimental/package/Team/Package/1.0.0/")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "namespace": "Team",
                      "name": "Package",
                      "version_number": "1.0.0",
                      "description": "Installed version",
                      "date_created": "2024-01-01T00:00:00Z",
                      "dependencies": []
                    }
                    """));
            }
            if (path.EndsWith("/2.0.0/changelog/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"changelog":"New release"}"""));
            throw new InvalidOperationException($"Unexpected Thunderstore route: {path}");
        });
        using var httpClient = new HttpClient(handler);
        var adapter = new ThunderstoreConnectAdapter(
            new ConnectApiClient(httpClient),
            new TestCredentialProvider());
        var modId = Guid.NewGuid();
        var gameId = Guid.NewGuid();
        var input = new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Local game",
            ModName = "Different local display name",
            Identity = CreateIdentity(
                modId,
                gameId,
                "Team-Package",
                "Different local display name",
                "1.0.0",
                "manifest.json (Thunderstore)",
                "https://thunderstore.io/c/example/p/Team/Package/"),
            ExistingSource = new ModConnectSource
            {
                ModId = modId,
                GameId = gameId,
                Platform = ConnectPlatform.Thunderstore,
                PlatformGameId = "example",
                PlatformModId = "Team-Package",
                PackageId = "Team-Package",
                InstalledVersion = "1.0.0",
                Status = ConnectSourceStatus.Potential
            }
        };

        var result = await adapter.FindMatchesAsync(input);

        var source = Assert.Single(result.Sources);
        Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
        Assert.True(result.IsPartial);
        Assert.Equal(ConnectSourceStatus.Confirmed, source.Status);
        Assert.Equal("Package", source.Name);
        Assert.Equal("Team Author", source.Author);
        Assert.Equal("1.0.0", source.InstalledVersion);
        Assert.Equal("1.0.0", source.DownloadedFileId);
        Assert.Equal(2, source.AvailableVersions.Count);
        Assert.Equal("New release", source.LatestChangelog);
        Assert.Equal("Team-Dependency", Assert.Single(source.Dependencies));
        Assert.Equal(3, handler.RequestCount);
    }

    [Fact]
    public async Task ThunderstoreDoesNotCallDeprecatedCommunityHistoryEndpoint()
    {
        var requestedPaths = new List<string>();
        var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requestedPaths.Add(path);
            if (path == "/api/experimental/community/")
                return Task.FromResult(JsonResponse("""{"results":[{"identifier":"example","name":"Local"}]}"""));
            if (path == "/api/experimental/package/Team/Package/")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "namespace": "Team",
                      "name": "Package",
                      "owner": "Team Author",
                      "package_url": "https://thunderstore.io/package/Team/Package/",
                      "latest": {
                        "version_number": "2.0.0",
                        "description": "Description",
                        "dependencies": []
                      },
                      "community_listings": [{"community": "example"}]
                    }
                    """));
            }
            if (path == "/api/experimental/package/Team/Package/2.0.0/")
                return Task.FromResult(JsonResponse("""
                    {
                      "namespace": "Team",
                      "name": "Package",
                      "version_number": "2.0.0",
                      "description": "Latest version",
                      "date_created": "2025-01-01T00:00:00Z",
                      "dependencies": []
                    }
                    """));
            if (path.EndsWith("/2.0.0/changelog/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"changelog":"Latest only"}"""));
            throw new InvalidOperationException($"Unexpected Thunderstore route: {path}");
        });
        using var httpClient = new HttpClient(handler);
        var adapter = new ThunderstoreConnectAdapter(
            new ConnectApiClient(httpClient),
            new TestCredentialProvider());
        var modId = Guid.NewGuid();
        var gameId = Guid.NewGuid();
        var result = await adapter.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Local",
            ModName = "Same display name is not evidence",
            Identity = CreateIdentity(
                modId,
                gameId,
                "Team-Package",
                "Same display name is not evidence",
                "2.0.0",
                "manifest.json (Thunderstore)",
                "https://thunderstore.io/c/example/p/Team/Package/"),
            ExistingSource = new ModConnectSource
            {
                ModId = modId,
                GameId = gameId,
                Platform = ConnectPlatform.Thunderstore,
                PlatformGameId = "example",
                PlatformModId = "Team-Package",
                PackageId = "Team-Package"
            }
        });

        var source = Assert.Single(result.Sources);
        Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
        Assert.True(result.IsPartial);
        Assert.DoesNotContain(requestedPaths, path => path.Contains("/frontend/", StringComparison.Ordinal));
        Assert.Single(source.AvailableVersions);
        Assert.Contains(source.Evidence, evidence => evidence.Kind == "VersionHistoryIncomplete");
        Assert.Equal(3, handler.RequestCount);
    }

    [Fact]
    public async Task ThunderstoreDoesNotAcceptAResponseForADifferentRequestedVersion()
    {
        var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/experimental/community/")
                return Task.FromResult(JsonResponse("""{"results":[{"identifier":"example","name":"Local"}]}"""));
            if (path == "/api/experimental/package/Team/Package/")
                return Task.FromResult(JsonResponse("""
                    {
                      "namespace": "Team",
                      "name": "Package",
                      "latest": {"version_number": "2.0.0"},
                      "community_listings": [{"community": "example"}]
                    }
                    """));
            if (path == "/api/experimental/package/Team/Package/1.0.0/")
                return Task.FromResult(JsonResponse("""
                    {
                      "namespace": "Team",
                      "name": "Package",
                      "version_number": "9.0.0"
                    }
                    """));
            if (path == "/api/experimental/package/Team/Package/2.0.0/changelog/")
                return Task.FromResult(JsonResponse("""{"markdown":"Latest changelog"}"""));
            throw new InvalidOperationException($"Unexpected Thunderstore route: {path}");
        });
        using var httpClient = new HttpClient(handler);
        var adapter = new ThunderstoreConnectAdapter(
            new ConnectApiClient(httpClient),
            new TestCredentialProvider());
        var modId = Guid.NewGuid();
        var gameId = Guid.NewGuid();
        var result = await adapter.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Local",
            ModName = "Package",
            Identity = CreateIdentity(
                modId,
                gameId,
                "Team-Package",
                "Package",
                "1.0.0",
                "manifest.json (Thunderstore)",
                "https://thunderstore.io/c/example/p/Team/Package/")
        });

        var source = Assert.Single(result.Sources);
        Assert.Equal("1.0.0", source.InstalledVersion);
        Assert.Equal("2.0.0", Assert.Single(source.AvailableVersions).Version);
        Assert.Equal("Latest changelog", source.LatestChangelog);
        Assert.Contains("Nie udało się potwierdzić dostępności", result.Diagnostic);
        Assert.Equal(4, handler.RequestCount);
    }

    [Fact]
    public async Task ThunderstoreDoesNotGuessNamespaceFromAmbiguousCompositePackageId()
    {
        var handler = new DelegateHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("Ambiguous IDs must not trigger a lookup."));
        using var httpClient = new HttpClient(handler);
        var adapter = new ThunderstoreConnectAdapter(
            new ConnectApiClient(httpClient),
            new TestCredentialProvider());
        var modId = Guid.NewGuid();
        var gameId = Guid.NewGuid();

        var result = await adapter.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Local",
            ModName = "Package-One",
            Identity = CreateIdentity(
                modId,
                gameId,
                "Team-Package-One",
                "Package-One",
                "1.0.0",
                "manifest.json (Thunderstore)",
                null)
        });

        Assert.Equal(ConnectPlatformOperationStatus.InsufficientEvidence, result.Status);
        Assert.Empty(result.Sources);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task ModIoRequiresCredentialAndUsesExactIdsAndFileMetadata()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "renamed-by-user.zip");
            await File.WriteAllTextAsync(archivePath, "mod archive bytes");
            var archiveMd5 = Convert.ToHexString(MD5.HashData(await File.ReadAllBytesAsync(archivePath)))
                .ToLowerInvariant();
            var handler = new DelegateHttpMessageHandler((request, _) =>
            {
                Assert.Equal("test-key", ParseQuery(request.RequestUri!.Query)["api_key"]);
                Assert.Equal("windows", Assert.Single(request.Headers.GetValues("X-Modio-Platform")));
                if (request.RequestUri.AbsolutePath.EndsWith("/mods/22", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse($$"""
                        {
                          "id": 22,
                          "game_id": 11,
                          "name": "Verified mod",
                          "summary": "Description",
                          "profile_url": "https://mod.io/g/11/m/22",
                          "date_updated": "2025-01-01T00:00:00Z",
                          "submitted_by": {"username": "Author"},
                          "modfile": {
                            "id": 44,
                            "filename": "archive.zip",
                            "version": "2.0.0",
                            "filesize": 100,
                            "date_added": "2025-01-01T00:00:00Z",
                            "filehash": {"md5": "{{archiveMd5}}"},
                            "changelog": "latest changes",
                            "platforms": [{"platform": "WINDOWS", "status": 1}]
                          },
                          "dependencies": []
                        }
                        """));
                }
                return Task.FromResult(JsonResponse($$"""
                    {
                      "data": [{
                        "id": 44,
                        "filename": "archive.zip",
                        "version": "2.0.0",
                        "filesize": 100,
                        "date_added": "2025-01-01T00:00:00Z",
                        "filehash": {"md5": "{{archiveMd5}}"},
                        "changelog": "latest changes",
                        "platforms": [{"platform": "WINDOWS", "status": 1}]
                      }],
                      "result_total": 1
                    }
                    """));
            });
            using var httpClient = new HttpClient(handler);
            var adapter = new ModIoConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider("test-key"));
            var modId = Guid.NewGuid();
            var gameId = Guid.NewGuid();
            var input = new ConnectDetectionInput
            {
                ModId = modId,
                GameId = gameId,
                GameName = "Local game",
                ModName = "Different name",
                ArchivePath = archivePath,
                ExistingSource = new ModConnectSource
                {
                    ModId = modId,
                    GameId = gameId,
                    Platform = ConnectPlatform.ModIo,
                    PlatformGameId = "11",
                    PlatformModId = "22",
                    DownloadedFileId = "44",
                    Status = ConnectSourceStatus.Potential
                }
            };

            var result = await adapter.FindMatchesAsync(input);

            var source = Assert.Single(result.Sources);
            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Equal(ConnectSourceStatus.Confirmed, source.Status);
            Assert.Equal("11", source.PlatformGameId);
            Assert.Equal("22", source.PlatformModId);
            Assert.Equal("44", source.DownloadedFileId);
            Assert.Equal("2.0.0", source.InstalledVersion);
            Assert.Equal("Author", source.Author);
            Assert.Equal(archiveMd5, Assert.Single(source.Files).Md5);
            Assert.Equal(1, Assert.Single(Assert.Single(source.Files).Platforms!).Status);
            Assert.Contains(source.Evidence, evidence =>
                evidence.Kind == "ModIoOriginalArchiveMd5"
                && evidence.Confidence == ModIdentityConfidence.Confirmed);
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModIoDoesNotAssociateRemoteFileWhenArchiveMd5Differs()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "repacked.zip");
            await File.WriteAllTextAsync(archivePath, "repacked contents");
            var handler = new DelegateHttpMessageHandler((request, _) =>
            {
                Assert.Equal("test-key", ParseQuery(request.RequestUri!.Query)["api_key"]);
                if (request.RequestUri.AbsolutePath.EndsWith("/mods/22", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse("""
                        {
                          "id": 22,
                          "game_id": 11,
                          "name": "Verified mod",
                          "profile_url": "https://mod.io/g/11/m/22",
                          "modfile": {
                            "id": 44,
                            "filename": "archive.zip",
                            "version": "1.0.0",
                            "filehash": {"md5": "00000000000000000000000000000000"}
                          }
                        }
                        """));
                }
                return Task.FromResult(JsonResponse("""
                    {
                      "data": [{
                        "id": 44,
                        "filename": "archive.zip",
                        "version": "1.0.0",
                        "filehash": {"md5": "00000000000000000000000000000000"}
                      }],
                      "result_total": 1
                    }
                    """));
            });
            using var httpClient = new HttpClient(handler);
            var adapter = new ModIoConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider("test-key"));
            var modId = Guid.NewGuid();
            var gameId = Guid.NewGuid();
            var input = new ConnectDetectionInput
            {
                ModId = modId,
                GameId = gameId,
                GameName = "Game",
                ModName = "Same display name",
                ArchivePath = archivePath,
                Identity = CreateIdentity(
                    modId,
                    gameId,
                    "local-id",
                    "Same display name",
                    "2.0.0",
                    "local manifest",
                    null),
                ExistingSource = new ModConnectSource
                {
                    ModId = modId,
                    GameId = gameId,
                    Platform = ConnectPlatform.ModIo,
                    PlatformGameId = "11",
                    PlatformModId = "22",
                    DownloadedFileId = "44",
                    InstalledVersion = "1.0.0",
                    Status = ConnectSourceStatus.Confirmed
                }
            };

            var result = await adapter.FindMatchesAsync(input);

            var source = Assert.Single(result.Sources);
            Assert.Equal(ConnectSourceStatus.Confirmed, source.Status);
            Assert.Null(source.DownloadedFileId);
            Assert.Equal("2.0.0", source.InstalledVersion);
            Assert.Contains(source.Evidence, evidence =>
                evidence.Kind == "ModIoArchiveMd5NoMatch"
                && evidence.Confidence == ModIdentityConfidence.Unknown);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModIoWithoutCredentialDoesNotSendRequestOrReportSuccess()
    {
        var handler = new DelegateHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("A missing key must stop before network access."));
        using var httpClient = new HttpClient(handler);
        var adapter = new ModIoConnectAdapter(
            new ConnectApiClient(httpClient),
            new TestCredentialProvider());
        var input = new ConnectDetectionInput
        {
            ModId = Guid.NewGuid(),
            GameId = Guid.NewGuid(),
            GameName = "Local game",
            ModName = "A mod",
            ExistingSource = new ModConnectSource
            {
                ModId = Guid.NewGuid(),
                GameId = Guid.NewGuid(),
                Platform = ConnectPlatform.ModIo,
                PlatformGameId = "11",
                PlatformModId = "22"
            }
        };
        input = input with
        {
            ExistingSource = input.ExistingSource! with
            {
                ModId = input.ModId,
                GameId = input.GameId
            }
        };

        var result = await adapter.FindMatchesAsync(input);

        Assert.Equal(ConnectPlatformOperationStatus.AuthenticationRequired, result.Status);
        Assert.Empty(result.Sources);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task ModIoRejectsInvalidCredentialWithoutEchoingIt()
    {
        var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            Assert.Equal("invalid-test-key", ParseQuery(request.RequestUri!.Query)["api_key"]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("invalid-test-key")
            });
        });
        using var httpClient = new HttpClient(handler);
        var adapter = new ModIoConnectAdapter(
            new ConnectApiClient(httpClient),
            new TestCredentialProvider("invalid-test-key"));
        var modId = Guid.NewGuid();
        var gameId = Guid.NewGuid();
        var input = new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Local",
            ModName = "Mod",
            ExistingSource = new ModConnectSource
            {
                ModId = modId,
                GameId = gameId,
                Platform = ConnectPlatform.ModIo,
                PlatformGameId = "11",
                PlatformModId = "22"
            }
        };

        var result = await adapter.FindMatchesAsync(input);

        Assert.Equal(ConnectPlatformOperationStatus.AuthenticationRequired, result.Status);
        Assert.Empty(result.Sources);
        Assert.DoesNotContain("invalid-test-key", result.Diagnostic);
    }

    [Fact]
    public async Task ApiClientHonorsRetryAfterAndRetriesOnlyTransientServerFailures()
    {
        var rateLimitHandler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30)) }
            }));
        using var rateLimitHttp = new HttpClient(rateLimitHandler);
        var rateLimitClient = new ConnectApiClient(rateLimitHttp);
        var rateResult = await rateLimitClient.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(HttpMethod.Get, "https://example.test/ratelimit/test"),
            ConnectPlatform.Thunderstore,
            new TestCredentialProvider());
        var blockedResult = await rateLimitClient.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(HttpMethod.Get, "https://example.test/ratelimit/test"),
            ConnectPlatform.Thunderstore,
            new TestCredentialProvider());
        Assert.Equal(ConnectPlatformOperationStatus.RateLimited, rateResult.Status);
        Assert.Equal(ConnectPlatformOperationStatus.RateLimited, blockedResult.Status);
        Assert.Equal(TimeSpan.FromSeconds(30), rateResult.RetryAfter);
        Assert.Equal(1, rateLimitHandler.RequestCount);

        var attempts = 0;
        var retryHandler = new DelegateHttpMessageHandler((_, _) =>
        {
            attempts++;
            return Task.FromResult(attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : JsonResponse("{}"));
        });
        using var retryHttp = new HttpClient(retryHandler);
        var retryResult = await new ConnectApiClient(retryHttp).SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(HttpMethod.Get, "https://example.test/retry"),
            ConnectPlatform.Thunderstore,
            new TestCredentialProvider());
        Assert.Equal(ConnectPlatformOperationStatus.Succeeded, retryResult.Status);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ApiClientPropagatesCallerCancellation()
    {
        var handler = new DelegateHttpMessageHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return JsonResponse("{}");
        });
        using var httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        var client = new ConnectApiClient(httpClient);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(HttpMethod.Get, "https://example.test/cancel"),
            ConnectPlatform.Thunderstore,
            new TestCredentialProvider(),
            cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task ModIoEndpointRateLimitDoesNotBlockOtherEndpointsButGlobalLimitDoes()
    {
        var endpointHandler = new DelegateHttpMessageHandler((request, _) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal)
                ? JsonResponse("{}")
                : new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Headers =
                    {
                        RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30))
                    },
                    Content = new StringContent("""{"error":{"code":429,"error_ref":11009,"message":"limited"}}""")
                }));
        using var endpointHttp = new HttpClient(endpointHandler);
        var endpointClient = new ConnectApiClient(endpointHttp);
        var endpointLimited = await endpointClient.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(
                HttpMethod.Get,
                "https://g-11.modapi.io/v1/games/11/mods/22"),
            ConnectPlatform.ModIo,
            new TestCredentialProvider("test-key"),
            requiresApiKey: true,
            apiKeyInQuery: true);
        var otherEndpoint = await endpointClient.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(
                HttpMethod.Get,
                "https://g-11.modapi.io/v1/games/11/mods/22/files"),
            ConnectPlatform.ModIo,
            new TestCredentialProvider("test-key"),
            requiresApiKey: true,
            apiKeyInQuery: true);

        Assert.Equal(ConnectPlatformOperationStatus.RateLimited, endpointLimited.Status);
        Assert.Equal(ConnectPlatformOperationStatus.Succeeded, otherEndpoint.Status);
        Assert.Equal(2, endpointHandler.RequestCount);

        var globalHandler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers =
                {
                    RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30))
                },
                Content = new StringContent("""{"error":{"code":429,"error_ref":11008,"message":"limited"}}""")
            }));
        using var globalHttp = new HttpClient(globalHandler);
        var globalClient = new ConnectApiClient(globalHttp);
        var globallyLimited = await globalClient.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(
                HttpMethod.Get,
                "https://g-11.modapi.io/v1/games/11"),
            ConnectPlatform.ModIo,
            new TestCredentialProvider("test-key"),
            requiresApiKey: true,
            apiKeyInQuery: true);
        var blockedGame = await globalClient.SendJsonAsync(
            () => ConnectApiClient.CreateJsonRequest(
                HttpMethod.Get,
                "https://g-12.modapi.io/v1/games/12"),
            ConnectPlatform.ModIo,
            new TestCredentialProvider("test-key"),
            requiresApiKey: true,
            apiKeyInQuery: true);

        Assert.Equal(ConnectPlatformOperationStatus.RateLimited, globallyLimited.Status);
        Assert.Equal(ConnectPlatformOperationStatus.RateLimited, blockedGame.Status);
        Assert.Equal(1, globalHandler.RequestCount);
    }

    [Fact]
    public async Task ConnectServiceReturnsStaleCacheExplicitlyWhenPlatformIsOffline()
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var source = new ModConnectSource
        {
            ModId = modId,
            GameId = gameId,
            Platform = ConnectPlatform.Thunderstore,
            PlatformGameId = "community",
            PlatformModId = "Team-Package",
            PackageId = "Team-Package",
            Status = ConnectSourceStatus.Potential
        };
        var adapter = new SequenceConnectAdapter(
            ConnectPlatform.Thunderstore,
            new ConnectPlatformLookupResult
            {
                Platform = ConnectPlatform.Thunderstore,
                Status = ConnectPlatformOperationStatus.Succeeded,
                Sources = [source],
                FetchedAt = DateTimeOffset.UtcNow.AddHours(-1)
            },
            new ConnectPlatformLookupResult
            {
                Platform = ConnectPlatform.Thunderstore,
                Status = ConnectPlatformOperationStatus.Offline,
                Diagnostic = "No network."
            });
        var repository = new TestConnectSourceRepository();
        var service = new ConnectService(
            new EmptyGameRepository(),
            new EmptyModRepository(),
            repository,
            [adapter]);
        var input = new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Local",
            ModName = "Similar names do not matter"
        };

        _ = await service.FindMatchesAsync(input);
        var result = Assert.Single(await service.FindMatchesAsync(input));

        Assert.Equal(2, adapter.CallCount);
        Assert.Equal(ConnectPlatformOperationStatus.Offline, result.Status);
        Assert.True(result.IsStale);
        Assert.Equal(source, Assert.Single(result.Sources));
        Assert.Contains("wymagają ponownej weryfikacji", result.Diagnostic);
        Assert.Equal(0, repository.VerifiedSaveCount);
    }

    [Fact]
    public async Task ConnectServiceCacheKeyIncludesPlatformSourceUrl()
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var identity = CreateIdentity(
            modId,
            gameId,
            "Team-Package",
            "Package",
            "1.0.0",
            "manifest.json (Thunderstore)",
            "https://thunderstore.io/c/first-community/p/Team/Package/");
        var firstSource = new ModConnectSource
        {
            ModId = modId,
            GameId = gameId,
            Platform = ConnectPlatform.Thunderstore,
            PlatformGameId = "first-community",
            PlatformModId = "Team-Package",
            PackageId = "Team-Package",
            Status = ConnectSourceStatus.Potential
        };
        var secondSource = firstSource with { PlatformGameId = "second-community" };
        var adapter = new SequenceConnectAdapter(
            ConnectPlatform.Thunderstore,
            Succeeded(ConnectPlatform.Thunderstore, firstSource),
            Succeeded(ConnectPlatform.Thunderstore, secondSource));
        var service = new ConnectService(
            new EmptyGameRepository(),
            new EmptyModRepository(),
            new TestConnectSourceRepository(),
            [adapter]);
        var input = new ConnectDetectionInput
        {
            ModId = modId,
            GameId = gameId,
            GameName = "Local",
            ModName = "Package",
            Identity = identity
        };

        _ = await service.FindMatchesAsync(input);
        var changedSourceUrl = await service.FindMatchesAsync(input with
        {
            Identity = identity with
            {
                SourceOrigin = "https://thunderstore.io/c/second-community/p/Team/Package/"
            }
        });

        Assert.Equal(2, adapter.CallCount);
        Assert.Equal("second-community", Assert.Single(Assert.Single(changedSourceUrl).Sources).PlatformGameId);
    }

    [Fact]
    public async Task ConnectServiceCacheFingerprintChangesWhenArchiveBytesChangeWithSameFileMetadata()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(root, "unchanged-name.zip");
            await File.WriteAllTextAsync(archivePath, "archive-A");
            var originalWriteTime = File.GetLastWriteTimeUtc(archivePath);
            var gameId = Guid.NewGuid();
            var modId = Guid.NewGuid();
            var firstSource = new ModConnectSource
            {
                ModId = modId,
                GameId = gameId,
                Platform = ConnectPlatform.Thunderstore,
                PlatformGameId = "first",
                PlatformModId = "Team-Package",
                Status = ConnectSourceStatus.Potential
            };
            var adapter = new SequenceConnectAdapter(
                ConnectPlatform.Thunderstore,
                Succeeded(ConnectPlatform.Thunderstore, firstSource),
                Succeeded(ConnectPlatform.Thunderstore, firstSource with { PlatformGameId = "second" }));
            var service = new ConnectService(
                new EmptyGameRepository(),
                new EmptyModRepository(),
                new TestConnectSourceRepository(),
                [adapter]);
            var input = new ConnectDetectionInput
            {
                ModId = modId,
                GameId = gameId,
                GameName = "Local",
                ModName = "Package",
                ArchivePath = archivePath,
                ArchiveFileName = Path.GetFileName(archivePath)
            };

            _ = await service.FindMatchesAsync(input);
            await File.WriteAllTextAsync(archivePath, "archive-B");
            File.SetLastWriteTimeUtc(archivePath, originalWriteTime);
            var changedArchive = await service.FindMatchesAsync(input);

            Assert.Equal(2, adapter.CallCount);
            Assert.Equal("second", Assert.Single(Assert.Single(changedArchive).Sources).PlatformGameId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConnectServiceEvictsOldCacheEntriesToKeepMemoryBounded()
    {
        var gameId = Guid.NewGuid();
        var adapter = new CountingPotentialConnectAdapter();
        var service = new ConnectService(
            new EmptyGameRepository(),
            new EmptyModRepository(),
            new TestConnectSourceRepository(),
            [adapter]);
        var inputs = Enumerable.Range(0, 33)
            .Select(_ => new ConnectDetectionInput
            {
                ModId = Guid.NewGuid(),
                GameId = gameId,
                GameName = "Local",
                ModName = "Mod"
            })
            .ToArray();

        foreach (var input in inputs)
            _ = await service.FindMatchesAsync(input);
        foreach (var input in inputs)
            _ = await service.FindMatchesAsync(input);

        Assert.True(adapter.CallCount > inputs.Length);
    }

    [Fact]
    public async Task ConnectServicePersistsOnlyOneUniqueConfirmedPlatformMatch()
    {
        var mod = new Mod { GameId = Guid.NewGuid(), Name = "Same local name" };
        var source = CreateConfirmedSource(
            mod.Id,
            mod.GameId,
            ConnectPlatform.NexusMods,
            "1704",
            "123");
        var adapter = new SequenceConnectAdapter(
            ConnectPlatform.NexusMods,
            new ConnectPlatformLookupResult
            {
                Platform = ConnectPlatform.NexusMods,
                Status = ConnectPlatformOperationStatus.Succeeded,
                Sources = [source]
            });
        var repository = new TestConnectSourceRepository();
        var service = new ConnectService(
            new EmptyGameRepository(),
            new SingleModRepository(mod),
            repository,
            [adapter]);

        var result = await service.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = mod.Id,
            GameId = mod.GameId,
            GameName = "Game",
            ModName = "A different name"
        });

        Assert.Equal(1, repository.VerifiedSaveCount);
        Assert.Equal(source, repository.SavedSource);
        Assert.Equal(ConnectSourceStatus.Confirmed, Assert.Single(Assert.Single(result).Sources).Status);
    }

    [Fact]
    public async Task ConnectServiceDoesNotChooseBetweenConfirmedPlatformMatches()
    {
        var mod = new Mod { GameId = Guid.NewGuid(), Name = "Same local name" };
        var nexus = CreateConfirmedSource(
            mod.Id,
            mod.GameId,
            ConnectPlatform.NexusMods,
            "1704",
            "123");
        var thunderstore = CreateConfirmedSource(
            mod.Id,
            mod.GameId,
            ConnectPlatform.Thunderstore,
            "valheim",
            "Team-Package",
            "Team-Package");
        var adapters = new IConnectPlatformAdapter[]
        {
            new SequenceConnectAdapter(ConnectPlatform.NexusMods, Succeeded(ConnectPlatform.NexusMods, nexus)),
            new SequenceConnectAdapter(ConnectPlatform.Thunderstore, Succeeded(ConnectPlatform.Thunderstore, thunderstore))
        };
        var repository = new TestConnectSourceRepository();
        var service = new ConnectService(
            new EmptyGameRepository(),
            new SingleModRepository(mod),
            repository,
            adapters);

        var results = await service.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = mod.Id,
            GameId = mod.GameId,
            GameName = "Game",
            ModName = "A different name"
        });

        Assert.Equal(0, repository.VerifiedSaveCount);
        Assert.All(results.SelectMany(result => result.Sources),
            source => Assert.Equal(ConnectSourceStatus.Potential, source.Status));
        Assert.All(results, result => Assert.Contains("Wiele platform", result.Diagnostic));
    }

    [Fact]
    public async Task ConnectServiceSkipsAutomaticLookupForManualSource()
    {
        var mod = new Mod { GameId = Guid.NewGuid(), Name = "Mod" };
        var adapter = new SequenceConnectAdapter(
            ConnectPlatform.NexusMods,
            Succeeded(ConnectPlatform.NexusMods, CreateConfirmedSource(
                mod.Id,
                mod.GameId,
                ConnectPlatform.NexusMods,
                "1704",
                "123")));
        var service = new ConnectService(
            new EmptyGameRepository(),
            new SingleModRepository(mod),
            new TestConnectSourceRepository(),
            [adapter]);

        var results = await service.FindMatchesAsync(new ConnectDetectionInput
        {
            ModId = mod.Id,
            GameId = mod.GameId,
            GameName = "Game",
            ModName = "Mod",
            ExistingSource = CreateConfirmedSource(
                mod.Id,
                mod.GameId,
                ConnectPlatform.NexusMods,
                "1704",
                "123") with { Status = ConnectSourceStatus.Manual }
        });

        Assert.Empty(results);
        Assert.Equal(0, adapter.CallCount);
    }

    [Fact]
    public async Task ConnectApiClientStreamsDownloadAndVerifiesPlatformChecksum()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("verified mod archive");
            var md5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
            var destination = Path.Combine(root, "download.zip");
            var handler = new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                }));
            using var httpClient = new HttpClient(handler);
            var progressValues = new List<ConnectDownloadProgress>();
            var client = new ConnectApiClient(httpClient);

            var result = await client.DownloadToFileAsync(
                new Uri("https://thunderstore.io/package/download/Team/Package/1.0.0/"),
                ConnectPlatform.Thunderstore,
                new TestCredentialProvider(),
                destination,
                bytes.Length,
                md5,
                progress: new InlineProgress<ConnectDownloadProgress>(progressValues.Add));

            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Equal(bytes.Length, result.Size);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                result.Sha256);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
            Assert.NotEmpty(progressValues);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CancelledDownloadRemovesPartialFileWithoutCreatingDestination()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bytes = new byte[256 * 1024];
            var handler = new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                }));
            using var httpClient = new HttpClient(handler);
            using var cancellation = new CancellationTokenSource();
            var destination = Path.Combine(root, "download.zip");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new ConnectApiClient(httpClient).DownloadToFileAsync(
                    new Uri("https://thunderstore.io/package/download/Team/Package/1.0.0/"),
                    ConnectPlatform.Thunderstore,
                    new TestCredentialProvider(),
                    destination,
                    bytes.Length,
                    progress: new InlineProgress<ConnectDownloadProgress>(_ => cancellation.Cancel()),
                    cancellationToken: cancellation.Token));

            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadWithIncorrectChecksumLeavesNoArchiveOrPartialFile()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("corrupted archive");
            var handler = new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                }));
            using var httpClient = new HttpClient(handler);

            var result = await new ConnectApiClient(httpClient).DownloadToFileAsync(
                new Uri("https://thunderstore.io/package/download/Team/Package/1.0.0/"),
                ConnectPlatform.Thunderstore,
                new TestCredentialProvider(),
                Path.Combine(root, "download.zip"),
                bytes.Length,
                new string('0', 32));

            Assert.Equal(ConnectPlatformOperationStatus.InvalidResponse, result.Status);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConnectApiClientRejectsOffPlatformRedirect()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var handler = new DelegateHttpMessageHandler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("https://example.invalid/archive.zip");
                return Task.FromResult(response);
            });
            using var httpClient = new HttpClient(handler);
            var destination = Path.Combine(root, "download.zip");
            var result = await new ConnectApiClient(httpClient).DownloadToFileAsync(
                new Uri("https://thunderstore.io/package/download/Team/Package/1.0.0/"),
                ConnectPlatform.Thunderstore,
                new TestCredentialProvider(),
                destination);

            Assert.Equal(ConnectPlatformOperationStatus.AccessDenied, result.Status);
            Assert.False(File.Exists(destination));
            Assert.Equal(1, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ThunderstoreDownloadRequiresExactApiVersionAndChecksum()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("Thunderstore package");
            var md5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
            var handler = new DelegateHttpMessageHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.Contains("/api/experimental/package/", StringComparison.Ordinal))
                {
                    var metadata = JsonSerializer.Serialize(new
                    {
                        @namespace = "Team",
                        name = "Package",
                        version_number = "1.2.3",
                        file_size = bytes.Length,
                        file_hash = new { md5 }
                    });
                    return Task.FromResult(JsonResponse(metadata));
                }

                Assert.Equal(
                    "/package/download/Team/Package/1.2.3/",
                    request.RequestUri.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            });
            using var httpClient = new HttpClient(handler);
            var adapter = new ThunderstoreConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider());
            var source = CreateConfirmedSource(
                Guid.NewGuid(),
                Guid.NewGuid(),
                ConnectPlatform.Thunderstore,
                "example-community",
                "Team-Package",
                "Team-Package") with
            {
                ModPageUrl = "https://thunderstore.io/c/example-community/p/Team/Package/"
            };
            var destination = Path.Combine(root, "package.zip");

            var result = await adapter.DownloadFileAsync(
                source,
                "1.2.3",
                "1.2.3",
                destination);

            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NexusDownloadKeepsApiKeyOnApiRequestAndDoesNotUseMd5AsIntegrity()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("Nexus package");
            var handler = new DelegateHttpMessageHandler((request, _) =>
            {
                if (request.RequestUri!.Host == "api.nexusmods.com")
                {
                    Assert.Contains("test-key", request.Headers.GetValues("apikey"));
                    return Task.FromResult(JsonResponse(
                        """[{"URI":"https://files.nexusmods.com/archive.zip"}]"""));
                }

                Assert.Equal("files.nexusmods.com", request.RequestUri.Host);
                Assert.False(request.Headers.Contains("apikey"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            });
            using var httpClient = new HttpClient(handler);
            var adapter = new NexusModsConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider(nexusApiKey: "test-key"));
            var source = CreateConfirmedSource(
                Guid.NewGuid(),
                Guid.NewGuid(),
                ConnectPlatform.NexusMods,
                "1704",
                "123") with
            {
                Evidence =
                [
                    new ConnectSourceEvidence
                    {
                        Kind = "NexusGameDomain",
                        Value = "example-game",
                        Confidence = ModIdentityConfidence.Confirmed
                    }
                ],
                Files =
                [
                    new ConnectRemoteFile
                    {
                        Id = "456",
                        Version = "2.0.0",
                        Size = bytes.Length,
                        Md5 = new string('0', 32)
                    }
                ]
            };
            var destination = Path.Combine(root, "nexus.zip");

            var result = await adapter.DownloadFileAsync(
                source,
                "456",
                "2.0.0",
                destination);

            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModIoDownloadUsesFreshLinkAndDoesNotForwardApiKeyToCdn(bool numericVersion)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("mod.io package");
            var md5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
            var handler = new DelegateHttpMessageHandler((request, _) =>
            {
                if (request.RequestUri!.Host == "g-1.modapi.io")
                {
                    Assert.Equal("test-key", ParseQuery(request.RequestUri.Query)["api_key"]);
                    if (request.RequestUri.AbsolutePath.EndsWith("/files/3", StringComparison.Ordinal))
                    {
                        var metadata = JsonSerializer.Serialize(new
                        {
                            id = "3",
                            game_id = "1",
                            mod_id = "2",
                            version = numericVersion ? null : "2.0.0",
                            version_major = numericVersion ? (int?)2 : null,
                            version_minor = numericVersion ? (int?)0 : null,
                            version_patch = numericVersion ? (int?)0 : null,
                            filename = "mod.zip",
                            filesize = bytes.Length,
                            filehash = new { md5 },
                            download = new
                            {
                                binary_url = "https://g-1.modapi.io/v1/games/1/mods/2/files/3/download/signature"
                            }
                        });
                        return Task.FromResult(JsonResponse(metadata));
                    }

                    var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                    redirect.Headers.Location = new Uri("https://cdn.mod.io/mod.zip");
                    return Task.FromResult(redirect);
                }

                Assert.Equal("cdn.mod.io", request.RequestUri.Host);
                Assert.DoesNotContain("api_key", request.RequestUri.Query, StringComparison.OrdinalIgnoreCase);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            });
            using var httpClient = new HttpClient(handler);
            var adapter = new ModIoConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider(modIoApiKey: "test-key"));
            var source = CreateConfirmedSource(
                Guid.NewGuid(),
                Guid.NewGuid(),
                ConnectPlatform.ModIo,
                "1",
                "2");
            var destination = Path.Combine(root, "modio.zip");

            var result = await adapter.DownloadFileAsync(
                source,
                "3",
                "2.0.0",
                destination);

            Assert.Equal(ConnectPlatformOperationStatus.Succeeded, result.Status);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
            Assert.Equal(3, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"version_major\":2")]
    [InlineData(",\"version_major\":2,\"version_label\":\"2.0.0\"")]
    public async Task ModIoDownloadRejectsFileMetadataWithoutConfirmedVersion(string versionFields)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var handler = new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    "{\"id\":\"3\",\"game_id\":\"1\",\"mod_id\":\"2\"" + versionFields
                    + ",\"download\":{\"binary_url\":\"https://g-1.modapi.io/v1/games/1/mods/2/files/3/download/signature\"}}")));
            using var httpClient = new HttpClient(handler);
            var adapter = new ModIoConnectAdapter(
                new ConnectApiClient(httpClient),
                new TestCredentialProvider(modIoApiKey: "test-key"));
            var source = CreateConfirmedSource(
                Guid.NewGuid(), Guid.NewGuid(), ConnectPlatform.ModIo, "1", "2");

            var result = await adapter.DownloadFileAsync(
                source, "3", "2.0.0", Path.Combine(root, "modio.zip"));

            Assert.Equal(ConnectPlatformOperationStatus.InvalidResponse, result.Status);
            Assert.Equal(1, handler.RequestCount);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModUpdateDownloadServiceRejectsUnconfirmedSources()
    {
        var service = new ModUpdateDownloadService([]);
        var source = CreateConfirmedSource(
            Guid.NewGuid(),
            Guid.NewGuid(),
            ConnectPlatform.NexusMods,
            "1704",
            "123") with { Status = ConnectSourceStatus.Potential };

        var result = await service.DownloadAsync(
            source,
            "456",
            "2.0.0",
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        Assert.Equal(ConnectPlatformOperationStatus.InsufficientEvidence, result.Status);
    }

    private static ModIdentity CreateIdentity(
        Guid modId,
        Guid gameId,
        string originalId,
        string name,
        string version,
        string metadataSource,
        string? sourceOrigin)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(originalId)))
            .ToLowerInvariant();
        return new ModIdentity
        {
            RelayModId = modId,
            GameId = gameId,
            OriginalId = originalId,
            Name = name,
            Version = version,
            SourceOrigin = sourceOrigin,
            ContentSha256 = hash,
            ArchiveSha256 = hash,
            WorkContentSignature = hash,
            AnalyzedArchiveSize = 1,
            AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow,
            MetadataSource = metadataSource,
            Confidence = ModIdentityConfidence.Confirmed
        };
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "RelayConnectTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static HttpResponseMessage JsonResponse(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private static ConnectPlatformLookupResult Succeeded(
        ConnectPlatform platform,
        ModConnectSource source) =>
        new()
        {
            Platform = platform,
            Status = ConnectPlatformOperationStatus.Succeeded,
            Sources = [source]
        };

    private static ModConnectSource CreateConfirmedSource(
        Guid modId,
        Guid gameId,
        ConnectPlatform platform,
        string platformGameId,
        string platformModId,
        string? packageId = null) =>
        new()
        {
            ModId = modId,
            GameId = gameId,
            Platform = platform,
            PlatformGameId = platformGameId,
            PlatformModId = platformModId,
            PackageId = packageId,
            Status = ConnectSourceStatus.Confirmed,
            RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
            LastVerifiedAt = DateTimeOffset.UtcNow
        };

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(
                parts => Uri.UnescapeDataString(parts[0]),
                parts => Uri.UnescapeDataString(parts.Length > 1 ? parts[1].Replace("+", " ") : string.Empty),
                StringComparer.Ordinal);

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return send(request, cancellationToken);
        }
    }

    private sealed class TestCredentialProvider(
        string? modIoApiKey = null,
        string? nexusApiKey = null) : IConnectCredentialProvider
    {
        public ValueTask<IConnectCredentialLease?> AcquireAsync(
            ConnectPlatform platform,
            ConnectCredentialKind kind = ConnectCredentialKind.ApiKey,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = (platform, kind) switch
            {
                (ConnectPlatform.ModIo, ConnectCredentialKind.ApiKey) => modIoApiKey,
                (ConnectPlatform.NexusMods, ConnectCredentialKind.ApiKey) => nexusApiKey,
                _ => null
            };
            return ValueTask.FromResult<IConnectCredentialLease?>(
                value is null ? null : new TestCredentialLease(kind, value.ToCharArray()));
        }
    }

    private sealed class TestCredentialLease(
        ConnectCredentialKind kind,
        char[] secret) : IConnectCredentialLease
    {
        public ConnectCredentialKind Kind { get; } = kind;
        public ReadOnlyMemory<char> Secret { get; } = secret;
        public void Dispose() => Array.Clear(secret);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Theory]
    [InlineData("https://evilnexusmods.com/skyrim/mods/123", false)]
    [InlineData("https://www.nexusmods.com/skyrim/mods/123?redirect=https://example.com", false)]
    [InlineData("https://www.nexusmods.com/skyrim/mods/123/download", false)]
    [InlineData("https://www.nexusmods.com/skyrim/mods/123", true)]
    [InlineData("https://www.nexusmods.com/games/skyrim/mods/123", true)]
    public async Task DependencyLookupRejectsForgedNexusUrls(string target, bool expectedLookup)
    {
        var adapter = new CountingPotentialConnectAdapter();
        var service = new ConnectService(
            new EmptyGameRepository(),
            new EmptyModRepository(),
            new TestConnectSourceRepository(),
            [adapter]);
        var result = new ModDependencyCheckResult
        {
            GameId = Guid.NewGuid(),
            RootModId = Guid.NewGuid(),
            DeclaringModId = Guid.NewGuid(),
            Status = ModDependencyCheckStatus.Missing,
            Kind = ModDependencyKind.Required,
            TargetKind = ModDependencyTargetKind.Mod,
            TargetIdentifier = target,
            RawDeclaration = target,
            Source = "manifest",
            Confidence = ModIdentityConfidence.Confirmed,
            AnalysisStatus = ModDependencyAnalysisStatus.Succeeded,
            Reason = "Brak zależności."
        };

        await service.FindDependencyMatchesAsync(result, target, "Test");

        Assert.Equal(expectedLookup ? 1 : 0, adapter.CallCount);
    }

    [Theory]
    [InlineData("https://thunderstore.io/p/Team/Example/", null)]
    [InlineData("https://thunderstore.io/c/game/p/Team/Example/", "game")]
    public async Task DependencyLookupRetainsExactThunderstorePackageAndCommunity(
        string target, string? community)
    {
        var adapter = new CapturingDependencyAdapter();
        var service = new ConnectService(
            new EmptyGameRepository(),
            new EmptyModRepository(),
            new TestConnectSourceRepository(),
            [adapter]);
        var result = new ModDependencyCheckResult
        {
            GameId = Guid.NewGuid(),
            RootModId = Guid.NewGuid(),
            DeclaringModId = Guid.NewGuid(),
            Status = ModDependencyCheckStatus.Missing,
            Kind = ModDependencyKind.Required,
            TargetKind = ModDependencyTargetKind.Package,
            TargetIdentifier = target,
            RawDeclaration = target,
            Source = "manifest",
            Confidence = ModIdentityConfidence.Confirmed,
            AnalysisStatus = ModDependencyAnalysisStatus.Succeeded,
            Reason = "Brak zależności."
        };

        await service.FindDependencyMatchesAsync(result, target, "Test");

        var source = Assert.IsType<ModConnectSource>(adapter.Input?.ExistingSource);
        Assert.Equal("Team-Example", source.PackageId);
        Assert.Equal(community, source.PlatformGameId);
    }

    private sealed class CapturingDependencyAdapter : IConnectPlatformAdapter
    {
        public ConnectPlatform Platform => ConnectPlatform.Thunderstore;
        public ConnectDetectionInput? Input { get; private set; }

        public Task<ConnectPlatformLookupResult> FindMatchesAsync(
            ConnectDetectionInput input,
            CancellationToken cancellationToken = default)
        {
            Input = input;
            return Task.FromResult(new ConnectPlatformLookupResult
            {
                Platform = Platform,
                Status = ConnectPlatformOperationStatus.NotFound
            });
        }
    }

    private sealed class SequenceConnectAdapter(
        ConnectPlatform platform,
        params ConnectPlatformLookupResult[] results) : IConnectPlatformAdapter
    {
        public ConnectPlatform Platform { get; } = platform;
        public int CallCount { get; private set; }

        public Task<ConnectPlatformLookupResult> FindMatchesAsync(
            ConnectDetectionInput input,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = results[Math.Min(CallCount, results.Length - 1)];
            CallCount++;
            return Task.FromResult(result);
        }
    }

    private sealed class CountingPotentialConnectAdapter : IConnectPlatformAdapter
    {
        public ConnectPlatform Platform => ConnectPlatform.NexusMods;
        public int CallCount { get; private set; }

        public Task<ConnectPlatformLookupResult> FindMatchesAsync(
            ConnectDetectionInput input,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(Succeeded(Platform, new ModConnectSource
            {
                ModId = input.ModId,
                GameId = input.GameId,
                Platform = Platform,
                PlatformModId = input.ModId.ToString("N"),
                Status = ConnectSourceStatus.Potential
            }));
        }
    }

    private sealed class EmptyGameRepository : IGameRepository
    {
        public Task<IReadOnlyList<Game>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Game>>([]);
        public Task<bool> IsInstallPathInUseAsync(
            string installPath,
            Guid? exceptGameId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
        public Task UpsertAsync(Game game, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class EmptyModRepository : IModRepository
    {
        public Task<IReadOnlyList<Mod>> GetByGameAsync(Guid gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Mod>>([]);
        public Task UpsertAsync(Mod mod, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class SingleModRepository(Mod mod) : IModRepository
    {
        public Task<IReadOnlyList<Mod>> GetByGameAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Mod>>(mod.GameId == gameId ? [mod] : []);
        public Task UpsertAsync(Mod mod, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(id == mod.Id);
    }

    private sealed class TestConnectSourceRepository : IModConnectSourceRepository
    {
        public int VerifiedSaveCount { get; private set; }
        public ModConnectSource? SavedSource { get; private set; }
        public Task<ModConnectSource?> GetAsync(
            Guid gameId,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(SavedSource?.GameId == gameId && SavedSource.ModId == modId ? SavedSource : null);
        public Task<IReadOnlyList<ModConnectSource>> GetSourcesByGameAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModConnectSource>>([]);
        public Task SetManualSourceAsync(
            ModConnectSource source,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<bool> SaveVerifiedSourceAsync(
            ModConnectSource source,
            CancellationToken cancellationToken = default)
        {
            VerifiedSaveCount++;
            SavedSource = source;
            return Task.FromResult(true);
        }
    }
}
