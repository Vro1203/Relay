using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Connect;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModUpdateDetectionTests
{
    [Theory]
    [InlineData("https://thunderstore.io/c/test-community/p/TestTeam/TestMod/", true)]
    [InlineData("https://thunderstore.io/c/other-community/p/TestTeam/TestMod/", false)]
    [InlineData("https://example.com/TestTeam/TestMod/", false)]
    [InlineData(null, false)]
    public async Task UpdateNotificationExposesOnlyCurrentMatchingOfficialPage(string? page, bool available)
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.Thunderstore);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            ModPageUrl = page,
            Files = [File("1.0.0", "file-1"), File("1.1.0", "file-11")]
        });

        await fixture.Service.CheckModAsync(fixture.Game.Id, fixture.Mod.Id, force: true);
        var notification = Assert.Single(await fixture.Service.GetActiveNotificationsAsync());

        Assert.Equal(available ? page : null, notification.UpdateUrl);
    }

    [Fact]
    public async Task ConfirmedWrongGameSuppressesExistingAndNewUpdateNotifications()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.Thunderstore);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files = [File("1.0.0", "file-1"), File("1.1.0", "file-11")]
        });
        await fixture.Service.CheckModAsync(fixture.Game.Id, fixture.Mod.Id, force: true);
        Assert.Single(await fixture.Service.GetActiveNotificationsAsync());
        var evidence = new TestMismatchEvidence { Message = "Inna gra" };
        var service = new ModUpdateDetectionService(
            new SqliteGameRepository(fixture.Paths), fixture.Mods, fixture.Mods,
            fixture.Connect, fixture.UpdateRepository, gameMismatchEvidence: evidence);

        Assert.Empty(await service.GetActiveNotificationsAsync());
        var result = await service.CheckModAsync(fixture.Game.Id, fixture.Mod.Id, force: true);
        Assert.Equal(ModUpdateCompatibility.Incompatible, result.GameCompatibility);
        Assert.Equal(1, fixture.Connect.RefreshCount);
        evidence.Message = null;
        Assert.Single(await service.GetActiveNotificationsAsync());
    }

    [Fact]
    public async Task DetectsStableUpdateAndPersistsReadNotificationWithoutChangingInstalledSource()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.Thunderstore);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Name = "Official mod name",
            Author = "Official author",
            Files =
            [
                File("1.0.0", "file-1"),
                File("1.1.0", "file-11", changelog: "Intermediate fixes"),
                File("1.2.0", "file-12", changelog: "Stable changes"),
                File("2.0.0-beta.1", "file-beta")
            ],
            AvailableVersions =
            [
                new ConnectRemoteVersion { Version = "1.1.0", FileId = "file-11", Changelog = "Intermediate fixes" },
                new ConnectRemoteVersion { Version = "1.2.0", FileId = "file-12", Changelog = "Stable changes" },
                new ConnectRemoteVersion { Version = "2.0.0-beta.1", FileId = "file-beta" }
            ]
        });

        await fixture.Service.BeginApplicationSessionAsync();
        var result = await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id,
            force: true);

        Assert.Equal(ModUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.2.0", result.AvailableVersion);
        Assert.Equal("file-12", result.AvailableFileId);
        Assert.Contains("[1.1.0]", result.Changelog);
        Assert.Contains("Intermediate fixes", result.Changelog);
        Assert.Contains("[1.2.0]", result.Changelog);
        Assert.Contains("Stable changes", result.Changelog);
        Assert.Equal("1.0.0", result.InstalledVersion);
        Assert.Equal("1.0.0", (await fixture.Mods.GetByGameAsync(fixture.Game.Id))
            .Single(candidate => candidate.Id == fixture.Mod.Id).Version);

        var notification = Assert.Single(await fixture.Service.GetActiveNotificationsAsync());
        Assert.Equal("Official mod name", notification.ModName);
        Assert.Equal("Official author", notification.Author);
        Assert.Equal("1.0.0", notification.InstalledVersion);
        Assert.Equal("1.2.0", notification.AvailableVersion);
        Assert.False(notification.IsRead);
        Assert.True(await fixture.Service.MarkNotificationReadAsync(notification.Id));

        var afterRestart = Assert.Single(await fixture.NewService().GetActiveNotificationsAsync());
        Assert.Equal(notification.Id, afterRestart.Id);
        Assert.True(afterRestart.IsRead);
        await fixture.Service.BeginApplicationSessionAsync();
        Assert.True(Assert.Single(await fixture.NewService().GetActiveNotificationsAsync()).IsRead);
        await fixture.Service.BeginApplicationSessionAsync();
        Assert.False(Assert.Single(await fixture.NewService().GetActiveNotificationsAsync()).IsRead);
        Assert.True(await fixture.Service.MarkNotificationReadAsync(notification.Id));
        await fixture.Service.BeginApplicationSessionAsync();
        Assert.True(Assert.Single(await fixture.NewService().GetActiveNotificationsAsync()).IsRead);
        await fixture.Service.BeginApplicationSessionAsync();
        Assert.False(Assert.Single(await fixture.NewService().GetActiveNotificationsAsync()).IsRead);
        Assert.Equal(
            ModUpdateStatus.UpdateAvailable,
            (await new SqliteModUpdateRepository(fixture.Paths).GetAsync(fixture.Game.Id, fixture.Mod.Id))?.Status);
    }

    [Fact]
    public async Task InvalidatingModStateRemovesItsUpdateAndAllowsImmediateRecheck()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.Thunderstore);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files = [File("1.0.0", "file-1"), File("1.1.0", "file-11")]
        });
        await fixture.Service.CheckModAsync(fixture.Game.Id, fixture.Mod.Id, force: true);
        Assert.Single(await fixture.Service.GetActiveNotificationsAsync());

        await fixture.Service.InvalidateAsync(fixture.Game.Id, fixture.Mod.Id);

        Assert.Empty(await fixture.Service.GetActiveNotificationsAsync());
        Assert.Null(await fixture.UpdateRepository.GetAsync(fixture.Game.Id, fixture.Mod.Id));
        await fixture.Service.CheckDueAsync(fixture.Game, [fixture.Mod]);
        Assert.Equal(2, fixture.Connect.RefreshCount);
    }

    [Fact]
    public async Task FailedApiCheckKeepsLastKnownUpdateInsteadOfClearingIt()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.Thunderstore);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files = [File("1.0.0", "file-1"), File("1.1.0", "file-11")],
            AvailableVersions = [new ConnectRemoteVersion { Version = "1.1.0", FileId = "file-11" }]
        });
        await fixture.Service.CheckModAsync(fixture.Game.Id, fixture.Mod.Id, force: true);

        fixture.Connect.Lookup = new ConnectPlatformLookupResult
        {
            Platform = ConnectPlatform.Thunderstore,
            Status = ConnectPlatformOperationStatus.Offline,
            Diagnostic = "Offline fixture"
        };
        var failed = await fixture.Service.CheckModAsync(fixture.Game.Id, fixture.Mod.Id, force: true);

        Assert.Equal(ModUpdateStatus.CheckFailed, failed.Status);
        Assert.Equal("1.1.0", failed.AvailableVersion);
        var notification = Assert.Single(await fixture.Service.GetActiveNotificationsAsync());
        Assert.Equal(ModUpdateStatus.CheckFailed, notification.Status);
        Assert.Equal("1.1.0", notification.AvailableVersion);
    }

    [Fact]
    public async Task NexusUpdateRequiresEvidenceForTheInstalledFileVariant()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.NexusMods);
        var current = File("1.0.0", "file-1") with
        {
            GroupId = "main",
            CategoryId = "1",
            IsPrimary = true
        };
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files =
            [
                current,
                File("1.2.0", "main-12") with
                {
                    GroupId = "main",
                    CategoryId = "1",
                    IsPrimary = true
                },
                File("9.0.0", "optional-90") with
                {
                    GroupId = "optional",
                    CategoryId = "3",
                    IsPrimary = false
                }
            ]
        });

        var result = await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id,
            force: true);

        Assert.Equal(ModUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.2.0", result.AvailableVersion);

        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files =
            [
                File("1.0.0", "file-1"),
                File("9.0.0", "unknown-90")
            ]
        });
        var unknown = await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id,
            force: true);
        Assert.Equal(ModUpdateStatus.Unknown, unknown.Status);
        Assert.Null(unknown.AvailableVersion);
    }

    [Fact]
    public async Task ModIoSelectsApprovedWindowsFileAndDoesNotRecommendPendingFile()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.ModIo);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files =
            [
                File("1.0", "file-1") with
                {
                    Platforms = [Platform("WINDOWS", 1)]
                },
                File("1.1", "file-11") with
                {
                    Platforms = [Platform("WINDOWS", 1)]
                },
                File("2.0", "file-20") with
                {
                    Platforms = [Platform("WINDOWS", 0)]
                }
            ]
        });

        var result = await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id,
            force: true);

        Assert.Equal(ModUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.1", result.AvailableVersion);
        Assert.Equal("file-11", result.AvailableFileId);
    }

    [Fact]
    public async Task ExplicitlyDeniedWindowsFileIsIncompatibleAndNotNotified()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.ModIo);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files =
            [
                File("1.0", "file-1") with { Platforms = [Platform("WINDOWS", 1)] },
                File("2.0", "file-20") with { Platforms = [Platform("WINDOWS", 2)] }
            ]
        });

        var result = await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id,
            force: true);

        Assert.Equal(ModUpdateStatus.Incompatible, result.Status);
        Assert.Equal("2.0", result.AvailableVersion);
        Assert.Empty(await fixture.Service.GetActiveNotificationsAsync());
    }

    [Fact]
    public async Task UnknownModIoWindowsStatusDoesNotBecomeAnIncompatibilityOrUpdate()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.ModIo);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files =
            [
                File("1.0", "file-1") with { Platforms = [Platform("WINDOWS", 1)] },
                File("2.0", "file-20") with { Platforms = [Platform("WINDOWS", -1)] }
            ]
        });

        var result = await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id,
            force: true);

        Assert.Equal(ModUpdateStatus.Unknown, result.Status);
        Assert.Null(result.AvailableVersion);
        Assert.Empty(await fixture.Service.GetActiveNotificationsAsync());
    }

    [Fact]
    public async Task InactiveNewerFileIsUnavailableRatherThanUpToDate()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.Thunderstore);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files =
            [
                File("1.0.0", "file-1"),
                File("2.0.0", "file-20") with { IsActive = false }
            ]
        });

        var result = await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id,
            force: true);

        Assert.Equal(ModUpdateStatus.Unavailable, result.Status);
        Assert.Null(result.AvailableVersion);
    }

    [Fact]
    public async Task NewerVersionLoaderMismatchDoesNotMarkInstalledVersionAsIncompatible()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.Thunderstore);
        var identity = new ModIdentity
        {
            RelayModId = fixture.Mod.Id,
            GameId = fixture.Game.Id,
            RequiredModLoader = "BepInEx 5",
            ContentSha256 = new string('a', 64),
            ArchiveSha256 = new string('b', 64),
            WorkContentSignature = new string('c', 64),
            AnalyzedArchiveSize = 1,
            AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow
        };
        var mod = fixture.Mod with { Identity = identity };
        await fixture.Mods.UpsertAsync(mod);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files =
            [
                File("1.0.0", "file-1"),
                File("2.0.0", "file-20")
            ],
            AvailableVersions =
            [
                new ConnectRemoteVersion
                {
                    Version = "2.0.0",
                    FileId = "file-20",
                    Dependencies = ["Team-MelonLoader"]
                }
            ]
        });

        var result = await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id,
            force: true);

        Assert.Equal(ModUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal(ModUpdateCompatibility.Incompatible, result.LoaderCompatibility);
        var update = Assert.Single(await fixture.Service.GetActiveNotificationsAsync());
        Assert.Equal("1.0.0", update.InstalledVersion);
        Assert.Equal("2.0.0", update.AvailableVersion);

        await fixture.Mods.UpsertAsync(mod with { Version = "2.0.0" });

        Assert.Empty(await fixture.UpdateRepository.GetActiveNotificationsAsync());
        var invalidated = await fixture.UpdateRepository.GetAsync(fixture.Game.Id, fixture.Mod.Id);
        Assert.Equal(ModUpdateStatus.Unknown, invalidated?.Status);
        Assert.Equal(string.Empty, invalidated?.SourceSignature);
        Assert.Null(invalidated?.LastSuccessfulCheckAt);
    }

    [Fact]
    public async Task BackgroundCheckIncludesDisabledModsAndRespectsSixtyMinuteCadence()
    {
        using var fixture = await ModUpdateFixture.CreateAsync(ConnectPlatform.Thunderstore);
        fixture.Connect.Lookup = Succeeded(fixture.Source with
        {
            Files = [File("1.0.0", "file-1")],
            AvailableVersions = [new ConnectRemoteVersion { Version = "1.0.0", FileId = "file-1" }]
        });

        await fixture.Service.CheckDueAsync(fixture.Game, [fixture.Mod]);
        await fixture.Service.CheckDueAsync(fixture.Game, [fixture.Mod]);

        Assert.Equal("WYŁĄCZONY", fixture.Mod.Status);
        Assert.Equal(1, fixture.Connect.RefreshCount);
        Assert.Equal(ModUpdateStatus.UpToDate, (await fixture.Service.CheckModAsync(
            fixture.Game.Id,
            fixture.Mod.Id)).Status);
    }

    private static ConnectPlatformLookupResult Succeeded(ModConnectSource source) =>
        new()
        {
            Platform = source.Platform,
            Status = ConnectPlatformOperationStatus.Succeeded,
            Sources = [source],
            FetchedAt = DateTimeOffset.UtcNow
        };

    private static ConnectRemoteFile File(
        string version,
        string id,
        string? changelog = null) =>
        new()
        {
            Id = id,
            Version = version,
            Changelog = changelog
        };

    private static ConnectRemotePlatform Platform(string name, int status) =>
        new()
        {
            Platform = name,
            Status = status
        };

    private sealed class ModUpdateFixture : IDisposable
    {
        private ModUpdateFixture(
            string root,
            AppDataPaths paths,
            Game game,
            Mod mod,
            ModConnectSource source,
            SqliteModRepository mods,
            SqliteModUpdateRepository updateRepository,
            MutableConnectService connect)
        {
            Root = root;
            Paths = paths;
            Game = game;
            Mod = mod;
            Source = source;
            Mods = mods;
            UpdateRepository = updateRepository;
            Connect = connect;
            Service = NewService();
        }

        public string Root { get; }
        public AppDataPaths Paths { get; }
        public Game Game { get; }
        public Mod Mod { get; }
        public ModConnectSource Source { get; }
        public SqliteModRepository Mods { get; }
        public SqliteModUpdateRepository UpdateRepository { get; }
        public MutableConnectService Connect { get; }
        public ModUpdateDetectionService Service { get; }

        public static async Task<ModUpdateFixture> CreateAsync(ConnectPlatform platform)
        {
            var root = Path.Combine(Path.GetTempPath(), $"RelayModUpdateTests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Update test game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var mod = new Mod
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                Name = "Update test mod",
                Version = "1.0.0",
                Status = "WYŁĄCZONY"
            };
            var source = new ModConnectSource
            {
                ModId = mod.Id,
                GameId = game.Id,
                Platform = platform,
                PlatformGameId = platform == ConnectPlatform.NexusMods ? "123" : "test-community",
                PlatformModId = platform == ConnectPlatform.NexusMods ? "456" : "TestTeam-TestMod",
                PackageId = platform == ConnectPlatform.Thunderstore ? "TestTeam-TestMod" : null,
                Name = mod.Name,
                InstalledVersion = "1.0.0",
                ModPageUrl = platform switch
                {
                    ConnectPlatform.NexusMods => "https://www.nexusmods.com/testgame/mods/456",
                    ConnectPlatform.Thunderstore => "https://thunderstore.io/c/test-community/p/TestTeam/TestMod/",
                    ConnectPlatform.ModIo => "https://mod.io/g/123/m/456",
                    _ => null
                },
                DownloadedFileId = "file-1",
                RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
                Status = ConnectSourceStatus.Confirmed,
                LastVerifiedAt = DateTimeOffset.UtcNow,
                Evidence =
                [
                    new ConnectSourceEvidence
                    {
                        Kind = "TestExactSource",
                        Value = "verified",
                        Confidence = ModIdentityConfidence.Confirmed
                    }
                ]
            };
            var modRepository = new SqliteModRepository(paths);
            await modRepository.UpsertAsync(mod);
            Assert.True(await modRepository.SaveVerifiedSourceAsync(source));

            var updates = new SqliteModUpdateRepository(paths);
            var connect = new MutableConnectService(source);
            return new ModUpdateFixture(root, paths, game, mod, source, modRepository, updates, connect);
        }

        public ModUpdateDetectionService NewService() =>
            new(
                new SqliteGameRepository(Paths),
                Mods,
                Mods,
                Connect,
                new SqliteModUpdateRepository(Paths));

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class TestMismatchEvidence : IGameMismatchEvidence
    {
        public string? Message { get; set; }
        public Task<string?> GetCachedMismatchAsync(Game game, Mod mod, CancellationToken cancellationToken = default) =>
            Task.FromResult(Message);
    }

    private sealed class MutableConnectService(ModConnectSource source) : IConnectService
    {
        public ConnectPlatformLookupResult Lookup { get; set; } = Succeeded(source with { Files = [] });
        public int RefreshCount { get; private set; }

        public Task<ModConnectSource?> GetSourceAsync(
            Guid gameId,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ModConnectSource?>(gameId == source.GameId && modId == source.ModId ? source : null);

        public Task<IReadOnlyList<ConnectDetectionInput>> GetDetectionInputsAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConnectDetectionInput>>([]);

        public Task<IReadOnlyList<ConnectPlatformLookupResult>> FindMatchesAsync(
            ConnectDetectionInput input,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>([]);

        public Task<IReadOnlyList<ConnectPlatformLookupResult>> FindDependencyMatchesAsync(
            ModDependencyCheckResult result,
            string? targetIdentifier,
            string? gameName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>([]);

        public Task<IReadOnlyList<ConnectPlatformLookupResult>> FindNexusBatchMatchesAsync(
            IReadOnlyCollection<ConnectDetectionInput> inputs,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>([]);

        public Task<ConnectPlatformLookupResult> RefreshSourceAsync(
            ConnectDetectionInput input,
            CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            return Task.FromResult(Lookup);
        }

        public Task SetManualSourceAsync(
            ModConnectSource source,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
