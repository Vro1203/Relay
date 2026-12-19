using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Connect;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class SmartDependencyFinderTests
{
    [Theory]
    [InlineData(true, false, "Other Game", true)]
    [InlineData(true, false, "Test Game", false)]
    [InlineData(false, false, "Other Game", false)]
    [InlineData(true, true, "Other Game", false)]
    public async Task GameMismatchRequiresFreshCompleteOfficialEvidence(
        bool complete, bool stale, string supportedGame, bool expectedMismatch)
    {
        var source = CreateSource(ConnectPlatform.Thunderstore,
            "https://thunderstore.io/p/Test/CombatLibrary/", "2.3.0") with
        {
            RecognitionMethod = ConnectRecognitionMethod.PlatformApi,
            LastVerifiedAt = DateTimeOffset.UtcNow,
            HasCompleteGameEvidence = complete,
            SupportedGameNames = [supportedGame]
        };
        var connect = new StubConnectService(new ConnectPlatformLookupResult
        {
            Platform = source.Platform,
            Status = ConnectPlatformOperationStatus.Succeeded,
            IsStale = stale,
            Sources = [source]
        });
        var game = new Game { Name = "Test Game", InstallPath = "fixture" };
        var mod = new Mod { GameId = game.Id, Name = "Fixture" };
        Assert.Equal(expectedMismatch, await connect.GetConfirmedGameMismatchAsync(game, mod) is not null);
        var match = Assert.Single(await new SmartDependencyFinder(connect).FindAsync(CreateMissingResult(), game.Name));
        if (expectedMismatch)
        {
            Assert.Null(match.OfficialPageUrl);
            Assert.Equal(SmartDependencyRecognitionStatus.SourceUnavailable, match.RecognitionStatus);
            Assert.Contains("Other Game", match.Diagnostic);
        }
    }

    [Fact]
    public async Task ReturnsConfirmedOfficialSourceWithCompatibleVersion()
    {
        var result = CreateMissingResult();
        var source = CreateSource(
            ConnectPlatform.Thunderstore,
            "https://thunderstore.io/p/Test/CombatLibrary/",
            "2.3.0");
        var finder = new SmartDependencyFinder(new StubConnectService(
            new ConnectPlatformLookupResult
            {
                Platform = ConnectPlatform.Thunderstore,
                Status = ConnectPlatformOperationStatus.Succeeded,
                Sources = [source],
                FetchedAt = DateTimeOffset.UtcNow
            }));

        var matches = await finder.FindAsync(result, "Test Game");

        var match = Assert.Single(matches);
        Assert.Equal(SmartDependencyRecognitionStatus.Confirmed, match.RecognitionStatus);
        Assert.Equal("2.3.0", match.CompatibleVersion);
        Assert.Equal("https://thunderstore.io/p/Test/CombatLibrary/", match.OfficialPageUrl);
    }

    [Fact]
    public async Task NeverExposesSuspiciousPageUrl()
    {
        var result = CreateMissingResult();
        var source = CreateSource(
            ConnectPlatform.NexusMods,
            "http://evil.example/download.exe",
            "2.3.0");
        var finder = new SmartDependencyFinder(new StubConnectService(
            new ConnectPlatformLookupResult
            {
                Platform = ConnectPlatform.NexusMods,
                Status = ConnectPlatformOperationStatus.Succeeded,
                Sources = [source],
                FetchedAt = DateTimeOffset.UtcNow
            }));

        var matches = await finder.FindAsync(result, "Test Game");

        var match = Assert.Single(matches);
        Assert.Null(match.OfficialPageUrl);
        Assert.NotEqual(SmartDependencyRecognitionStatus.Confirmed, match.RecognitionStatus);
    }

    [Fact]
    public async Task NeverExposesOfficialDomainWithDifferentModIdentifier()
    {
        var source = CreateSource(
            ConnectPlatform.Thunderstore,
            "https://thunderstore.io/p/Test/Other/",
            "2.3.0");
        var finder = new SmartDependencyFinder(new StubConnectService(new ConnectPlatformLookupResult
        {
            Platform = ConnectPlatform.Thunderstore,
            Status = ConnectPlatformOperationStatus.Succeeded,
            Sources = [source]
        }));

        var match = Assert.Single(await finder.FindAsync(CreateMissingResult(), "Game"));
        Assert.NotEqual(SmartDependencyRecognitionStatus.Confirmed, match.RecognitionStatus);
        Assert.Null(match.OfficialPageUrl);
    }

    [Theory]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://www.nexusmods.com/skyrim/mods/123", true)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://www.nexusmods.com/games/skyrim/mods/123", true)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://www.nexusmods.com/skyrim/mods/456", false)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://www.nexusmods.com/skyrim/mods/123/download.exe", false)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://www.nexusmods.com/skyrim/mods/123?redirect=https://evil.example", false)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://www.nexusmods.com/skyrim/mods/123#redirect", false)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://user@www.nexusmods.com/skyrim/mods/123", false)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://evilnexusmods.com/skyrim/mods/123", false)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://www.nexusmods.com/skyrim//mods/123", false)]
    [InlineData(ConnectPlatform.NexusMods, "skyrim", "123", null, "https://www.nexusmods.com/skyrim/mods/%31%32%33%2fother", false)]
    [InlineData(ConnectPlatform.Thunderstore, "game", "Test-CombatLibrary", "Test-CombatLibrary", "https://thunderstore.io/p/Test/CombatLibrary/", true)]
    [InlineData(ConnectPlatform.Thunderstore, "game", "Test-CombatLibrary", "Test-CombatLibrary", "https://thunderstore.io/package/Test/CombatLibrary/", true)]
    [InlineData(ConnectPlatform.Thunderstore, "game", "Test-CombatLibrary", "Test-CombatLibrary", "https://thunderstore.io/package/Test/Other/", false)]
    [InlineData(ConnectPlatform.Thunderstore, "game", "Test-CombatLibrary", "Test-CombatLibrary", "https://thunderstore.io/c/game/p/Test/CombatLibrary/", true)]
    [InlineData(ConnectPlatform.Thunderstore, "game", "Test-CombatLibrary", "Test-CombatLibrary", "https://thunderstore.io/p/Test/Other/", false)]
    [InlineData(ConnectPlatform.Thunderstore, "game", "Other-Mod", "Test-CombatLibrary", "https://thunderstore.io/p/Test/CombatLibrary/", false)]
    [InlineData(ConnectPlatform.Thunderstore, "game", "Test-Foo-Bar", "Test-Foo-Bar", "https://thunderstore.io/p/Test-Foo/Bar/", false)]
    [InlineData(ConnectPlatform.ModIo, "42", "123", null, "https://mod.io/g/42/m/123", true)]
    [InlineData(ConnectPlatform.ModIo, "42", "123", null, "https://mod.io/g/42/m/124", false)]
    [InlineData(ConnectPlatform.ModIo, "42", "123", null, "https://mod.io/g/42/m/123/files", false)]
    [InlineData(ConnectPlatform.ModIo, "42", "123", null, "https://mod.io.evil.example/g/42/m/123", false)]
    [InlineData(ConnectPlatform.ModIo, "42", "123", null, "https://mod.io:444/g/42/m/123", false)]
    [InlineData(ConnectPlatform.ModIo, "42", null, null, "https://mod.io/g/42/m/123", false)]
    [InlineData(ConnectPlatform.ModIo, "42", "123", null, "https://mod.io/g/game-slug/m/mod-slug", false)]
    public void OfficialPagesMustMatchPlatformAndExactIdentifiers(
        ConnectPlatform platform, string gameId, string? modId, string? packageId, string url, bool expected)
    {
        Assert.Equal(expected, ConnectOfficialPageValidator.TryValidate(
            platform, gameId, modId, packageId, url, out _));
    }

    [Fact]
    public async Task MissingCompatibleVersionDoesNotExposeAnUnrelatedReleaseDate()
    {
        var source = CreateSource(
            ConnectPlatform.Thunderstore,
            "https://thunderstore.io/p/Test/CombatLibrary/",
            "1.0.0") with
        {
            Files = [new ConnectRemoteFile
            {
                Id = "old",
                Version = "1.0.0",
                CreatedAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)
            }]
        };
        var finder = new SmartDependencyFinder(new StubConnectService(new ConnectPlatformLookupResult
        {
            Platform = ConnectPlatform.Thunderstore,
            Status = ConnectPlatformOperationStatus.Succeeded,
            Sources = [source]
        }));

        var match = Assert.Single(await finder.FindAsync(CreateMissingResult(), "Game"));
        Assert.Equal(SmartDependencyRecognitionStatus.Confirmed, match.RecognitionStatus);
        Assert.Null(match.CompatibleVersion);
        Assert.Null(match.ReleaseDate);
    }

    [Fact]
    public async Task StaleLookupDoesNotExposeConfirmedLink()
    {
        var source = CreateSource(
            ConnectPlatform.Thunderstore,
            "https://thunderstore.io/p/Test/CombatLibrary/",
            "2.3.0");
        var finder = new SmartDependencyFinder(new StubConnectService(new ConnectPlatformLookupResult
        {
            Platform = ConnectPlatform.Thunderstore,
            Status = ConnectPlatformOperationStatus.Succeeded,
            IsStale = true,
            Sources = [source]
        }));

        var match = Assert.Single(await finder.FindAsync(CreateMissingResult(), "Game"));
        Assert.Equal(SmartDependencyRecognitionStatus.Potential, match.RecognitionStatus);
        Assert.Null(match.OfficialPageUrl);
    }

    [Fact]
    public async Task UnavailableVersionsAreNotPresentedAsCompatible()
    {
        var source = CreateSource(
            ConnectPlatform.Thunderstore,
            "https://thunderstore.io/p/Test/CombatLibrary/",
            "2.3.0") with
        {
            AvailableVersions =
            [
                new ConnectRemoteVersion { Version = "2.0.0", IsActive = false },
                new ConnectRemoteVersion { Version = "2.1.0", IsDeprecated = true }
            ]
        };
        var finder = new SmartDependencyFinder(new StubConnectService(new ConnectPlatformLookupResult
        {
            Platform = ConnectPlatform.Thunderstore,
            Status = ConnectPlatformOperationStatus.Succeeded,
            Sources = [source]
        }));

        var match = Assert.Single(await finder.FindAsync(CreateMissingResult(), "Game"));
        Assert.Null(match.CompatibleVersion);
        Assert.Null(match.ReleaseDate);
    }

    [Fact]
    public async Task VersionDateUsesOnlyTheMatchingFile()
    {
        var correctDate = new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var source = CreateSource(
            ConnectPlatform.Thunderstore,
            "https://thunderstore.io/p/Test/CombatLibrary/",
            "2.3.0") with
        {
            AvailableVersions = [new ConnectRemoteVersion { Version = "2.3.0", FileId = "selected" }],
            Files =
            [
                new ConnectRemoteFile { Id = "other", Version = "2.3.0", CreatedAt = correctDate.AddDays(-1) },
                new ConnectRemoteFile { Id = "selected", Version = "2.3.0", CreatedAt = correctDate }
            ]
        };
        var finder = new SmartDependencyFinder(new StubConnectService(new ConnectPlatformLookupResult
        {
            Platform = ConnectPlatform.Thunderstore,
            Status = ConnectPlatformOperationStatus.Succeeded,
            Sources = [source]
        }));

        var match = Assert.Single(await finder.FindAsync(CreateMissingResult(), "Game"));
        Assert.Equal(correctDate, match.ReleaseDate);
    }

    [Fact]
    public async Task DistinguishesConnectionFailureFromMissingSource()
    {
        var result = CreateMissingResult();
        var finder = new SmartDependencyFinder(new StubConnectService(
            new ConnectPlatformLookupResult
            {
                Platform = ConnectPlatform.Thunderstore,
                Status = ConnectPlatformOperationStatus.Offline,
                Diagnostic = "Brak internetu.",
                FetchedAt = DateTimeOffset.UtcNow
            }));

        var matches = await finder.FindAsync(result, "Test Game");

        var match = Assert.Single(matches);
        Assert.Equal(SmartDependencyRecognitionStatus.LookupFailed, match.RecognitionStatus);
    }

    private static ModDependencyCheckResult CreateMissingResult() =>
        new()
        {
            GameId = Guid.NewGuid(),
            RootModId = Guid.NewGuid(),
            DeclaringModId = Guid.NewGuid(),
            Status = ModDependencyCheckStatus.Missing,
            Kind = ModDependencyKind.Required,
            TargetKind = ModDependencyTargetKind.Package,
            TargetIdentifier = "Test-CombatLibrary",
            RequiredVersion = "2.0.0",
            VersionConstraintKind = ModDependencyVersionConstraintKind.Minimum,
            RawDeclaration = "Test-CombatLibrary",
            Source = "manifest.json",
            Confidence = ModIdentityConfidence.Confirmed,
            AnalysisStatus = ModDependencyAnalysisStatus.Succeeded,
            Reason = "Brak wymaganej zależności."
        };

    private static ModConnectSource CreateSource(
        ConnectPlatform platform,
        string pageUrl,
        string version) =>
        new()
        {
            ModId = Guid.NewGuid(),
            GameId = Guid.NewGuid(),
            Platform = platform,
            PlatformModId = "Test-CombatLibrary",
            PlatformGameId = "game",
            PackageId = "Test-CombatLibrary",
            Name = "Combat Library",
            Author = "CombatStudio",
            ModPageUrl = pageUrl,
            Status = ConnectSourceStatus.Confirmed,
            RecognitionMethod = ConnectRecognitionMethod.PlatformManifest,
            AvailableVersions =
            [
                new ConnectRemoteVersion
                {
                    Version = version,
                    PublishedAt = new DateTimeOffset(2026, 2, 4, 0, 0, 0, TimeSpan.Zero)
                }
            ]
        };

    private sealed class StubConnectService(ConnectPlatformLookupResult lookup) : IConnectService
    {
        public Task<ModConnectSource?> GetSourceAsync(
            Guid gameId,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ModConnectSource?>(null);

        public Task<IReadOnlyList<ConnectDetectionInput>> GetDetectionInputsAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConnectDetectionInput>>([]);

        public Task<IReadOnlyList<ConnectPlatformLookupResult>> FindMatchesAsync(
            ConnectDetectionInput input,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>([lookup]);

        public Task<IReadOnlyList<ConnectPlatformLookupResult>> FindDependencyMatchesAsync(
            ModDependencyCheckResult result,
            string? targetIdentifier,
            string? gameName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>([lookup]);

        public Task<IReadOnlyList<ConnectPlatformLookupResult>> FindNexusBatchMatchesAsync(
            IReadOnlyCollection<ConnectDetectionInput> inputs,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>([]);

        public Task<ConnectPlatformLookupResult> RefreshSourceAsync(
            ConnectDetectionInput input,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(lookup);

        public Task SetManualSourceAsync(
            ModConnectSource source,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
