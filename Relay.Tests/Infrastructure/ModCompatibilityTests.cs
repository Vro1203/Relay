using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModCompatibilityTests
{
    [Fact]
    public async Task RefreshAsync_PotentialConflictWarnsAndConfirmedConflictIncompatibility()
    {
        var gameId = Guid.NewGuid();
        var first = CreateMod(gameId, "First", "AKTYWNY");
        var second = CreateMod(gameId, "Second", "AKTYWNY");
        var checks = new[]
        {
            CreateCheck(gameId, first.Id, ModDependencyCheckStatus.Satisfied, ModDependencyKind.Required),
            CreateCheck(gameId, second.Id, ModDependencyCheckStatus.Satisfied, ModDependencyKind.Required)
        };
        var loadOrder = CreateLoadOrder(gameId, [first.Id, second.Id]);
        var service = new ModCompatibilityService(new FixedCompatibilityRepository());

        var potential = await service.EvaluateAsync(
            CreateGame(gameId),
            [first, second],
            checks,
            loadOrder,
            conflictCheck: new ModConflictCheckRecord
            {
                GameId = gameId,
                Status = ModConflictCheckStatus.Potential,
                Findings =
                [
                    new ModConflictCheckFinding
                    {
                        EdgeId = Guid.NewGuid(),
                        ModIds = [first.Id, second.Id],
                        State = ModConflictState.PotentialConflict,
                        Reason = "Potential",
                        Severity = ModConflictSeverity.Medium,
                        Confidence = ModConflictConfidence.Medium,
                        Source = "Test",
                        Scope = ModConflictScope.Current,
                        IsActiveConflict = true
                    }
                ],
                CheckedAt = DateTimeOffset.UtcNow,
                Snapshot = "test"
            });
        Assert.Equal(ModCompatibilityState.Warning, potential.State);
        Assert.Equal(100, potential.Percent);

        var confirmed = await service.EvaluateAsync(
            CreateGame(gameId),
            [first, second],
            checks,
            loadOrder,
            conflictCheck: new ModConflictCheckRecord
            {
                GameId = gameId,
                Status = ModConflictCheckStatus.Confirmed,
                Findings =
                [
                    new ModConflictCheckFinding
                    {
                        EdgeId = Guid.NewGuid(),
                        ModIds = [first.Id, second.Id],
                        State = ModConflictState.FileConflict,
                        Reason = "Confirmed",
                        Severity = ModConflictSeverity.Major,
                        Confidence = ModConflictConfidence.High,
                        Source = "Test",
                        Scope = ModConflictScope.Current,
                        IsActiveConflict = true
                    }
                ],
                CheckedAt = DateTimeOffset.UtcNow,
                Snapshot = "test"
            });
        Assert.Equal(ModCompatibilityState.Incompatible, confirmed.State);
        Assert.Equal(0, confirmed.PositivelyVerifiedMods);
    }

    [Fact]
    public async Task RefreshAsync_CountsOptionalMissingAsVerified()
    {
        var gameId = Guid.NewGuid();
        var mod = CreateMod(gameId, "Active mod", "AKTYWNY");
        var service = new ModCompatibilityService(new FixedCompatibilityRepository());

        var result = await service.RefreshAsync(
            CreateGame(gameId),
            [mod],
            [CreateCheck(gameId, mod.Id, ModDependencyCheckStatus.OptionalMissing, ModDependencyKind.Optional)],
            CreateLoadOrder(gameId, [mod.Id]));

        Assert.Equal(ModCompatibilityState.Compatible, result.State);
        Assert.Equal(100, result.Percent);
        Assert.Equal(1, result.PositivelyVerifiedMods);
        Assert.Equal("#009DFF", result.ColorHex);
    }

    [Fact]
    public async Task RefreshAsync_DoesNotCountUnknownAsVerified()
    {
        var gameId = Guid.NewGuid();
        var mod = CreateMod(gameId, "Uncertain mod", "AKTYWNY");
        var service = new ModCompatibilityService(new FixedCompatibilityRepository());

        var result = await service.RefreshAsync(
            CreateGame(gameId),
            [mod],
            [CreateCheck(gameId, mod.Id, ModDependencyCheckStatus.Unknown, ModDependencyKind.Required)],
            CreateLoadOrder(gameId, [mod.Id]));

        Assert.Equal(ModCompatibilityState.Warning, result.State);
        Assert.Equal(0, result.Percent);
        Assert.Equal(0, result.PositivelyVerifiedMods);
        Assert.Equal("#FFC52E", result.ColorHex);
    }

    [Fact]
    public async Task RefreshAsync_CountsEachModOnceWhenItHasMultipleProblems()
    {
        var gameId = Guid.NewGuid();
        var verifiedMod = CreateMod(gameId, "Verified mod", "AKTYWNY");
        var affectedMod = CreateMod(gameId, "Affected mod", "AKTYWNY");
        var checks = new[]
        {
            CreateCheck(gameId, verifiedMod.Id, ModDependencyCheckStatus.Satisfied, ModDependencyKind.Required),
            CreateCheck(gameId, affectedMod.Id, ModDependencyCheckStatus.Missing, ModDependencyKind.Required) with
            {
                Results =
                [
                    CreateCheckResult(
                        gameId,
                        affectedMod.Id,
                        ModDependencyCheckStatus.Missing,
                        ModDependencyKind.Required),
                    CreateCheckResult(
                        gameId,
                        affectedMod.Id,
                        ModDependencyCheckStatus.VersionMismatch,
                        ModDependencyKind.LoaderVersion)
                ]
            }
        };
        var service = new ModCompatibilityService(new FixedCompatibilityRepository());

        var result = await service.RefreshAsync(
            CreateGame(gameId),
            [verifiedMod, affectedMod],
            checks,
            CreateLoadOrder(gameId, [verifiedMod.Id, affectedMod.Id]));

        Assert.Equal(50, result.Percent);
        Assert.Equal(1, result.PositivelyVerifiedMods);
        Assert.Equal(1, result.UnverifiedMods);
    }

    [Fact]
    public async Task RefreshAsync_NeverRoundsIncompleteLargeLibrariesUpToFullCompatibility()
    {
        var gameId = Guid.NewGuid();
        var mods = Enumerable.Range(0, 10_000)
            .Select(index => CreateMod(gameId, $"Mod {index}", "AKTYWNY")).ToArray();
        var checks = mods.Select((mod, index) => CreateCheck(
            gameId, mod.Id,
            index == 0 ? ModDependencyCheckStatus.Unknown : ModDependencyCheckStatus.Satisfied,
            ModDependencyKind.Required)).ToArray();
        var service = new ModCompatibilityService(new FixedCompatibilityRepository());

        var result = await service.RefreshAsync(
            CreateGame(gameId), mods, checks, CreateLoadOrder(gameId, mods.Select(mod => mod.Id).ToArray()));

        Assert.Equal(9_999, result.PositivelyVerifiedMods);
        Assert.Equal(1, result.UnverifiedMods);
        Assert.Equal(99, result.Percent);
        Assert.Equal(ModCompatibilityState.Warning, result.State);
    }

    [Fact]
    public async Task RefreshAsync_UsesRedForConfirmedIncompatibility()
    {
        var gameId = Guid.NewGuid();
        var mod = CreateMod(gameId, "Incompatible mod", "AKTYWNY");
        var incompatibility = CreateCheck(
            gameId,
            mod.Id,
            ModDependencyCheckStatus.Conflict,
            ModDependencyKind.Incompatible) with
        {
            Results =
            [
                CreateCheckResult(
                    gameId,
                    mod.Id,
                    ModDependencyCheckStatus.Conflict,
                    ModDependencyKind.Incompatible) with { IsProblem = true }
            ]
        };
        var service = new ModCompatibilityService(new FixedCompatibilityRepository());

        var result = await service.RefreshAsync(
            CreateGame(gameId),
            [mod],
            [incompatibility],
            CreateLoadOrder(gameId, [mod.Id]));

        Assert.Equal(ModCompatibilityState.Incompatible, result.State);
        Assert.Equal(0, result.Percent);
        Assert.Equal("#FF4F58", result.ColorHex);
        Assert.False(string.IsNullOrWhiteSpace(result.SevereIssueSignature));
    }

    [Fact]
    public async Task RefreshAsync_ReportsNoDataWhenThereAreNoActiveMods()
    {
        var gameId = Guid.NewGuid();
        var inactiveMod = CreateMod(gameId, "Inactive mod", "WYŁĄCZONY");
        var service = new ModCompatibilityService(new FixedCompatibilityRepository());

        var result = await service.RefreshAsync(
            CreateGame(gameId),
            [inactiveMod],
            [],
            CreateLoadOrder(gameId, []));

        Assert.Equal(ModCompatibilityState.NoData, result.State);
        Assert.Null(result.Percent);
        Assert.Equal(0, result.ActiveMods);
        Assert.Equal("#4D5A66", result.ColorHex);
    }

    [Fact]
    public async Task EvaluateAsync_DoesNotPersistTheBackgroundResult()
    {
        var gameId = Guid.NewGuid();
        var repository = new FixedCompatibilityRepository();
        var mod = CreateMod(gameId, "Active mod", "AKTYWNY");
        var service = new ModCompatibilityService(repository);

        var result = await service.EvaluateAsync(
            CreateGame(gameId),
            [mod],
            [CreateCheck(gameId, mod.Id, ModDependencyCheckStatus.Satisfied, ModDependencyKind.Required)],
            CreateLoadOrder(gameId, [mod.Id]) with { Status = ModLoadOrderStatus.NotRequired });

        Assert.Equal(100, result.Percent);
        Assert.Null(repository.SavedRecord);
    }

    [Fact]
    public async Task GetCurrentAsync_RejectsResultsAfterSnapshotChanges()
    {
        var gameId = Guid.NewGuid();
        var repository = new FixedCompatibilityRepository();
        var mod = CreateMod(gameId, "Active mod", "AKTYWNY");
        var game = CreateGame(gameId);
        var service = new ModCompatibilityService(repository);

        await service.RefreshAsync(
            game,
            [mod],
            [CreateCheck(gameId, mod.Id, ModDependencyCheckStatus.Satisfied, ModDependencyKind.Required)],
            CreateLoadOrder(gameId, [mod.Id]));

        Assert.NotNull(await service.GetCurrentAsync(game, [mod]));
        repository.Snapshot = "changed";
        Assert.Null(await service.GetCurrentAsync(game, [mod]));
    }

    private static Game CreateGame(Guid gameId) =>
        new() { Id = gameId, Name = "Compatibility fixture", InstallPath = "fixture" };

    private static Mod CreateMod(Guid gameId, string name, string status)
    {
        var modId = Guid.NewGuid();
        return new Mod
        {
            Id = modId,
            GameId = gameId,
            Name = name,
            Status = status,
            Identity = new ModIdentity
            {
                RelayModId = modId,
                GameId = gameId,
                ContentSha256 = "content",
                ArchiveSha256 = "archive",
                WorkContentSignature = "work",
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow,
                DependencyAnalysis = new ModDependencyAnalysis
                {
                    Status = ModDependencyAnalysisStatus.Succeeded
                }
            }
        };
    }

    private static ModDependencyCheckRecord CreateCheck(
        Guid gameId,
        Guid modId,
        ModDependencyCheckStatus status,
        ModDependencyKind kind) =>
        new()
        {
            GameId = gameId,
            SourceModId = modId,
            CheckedAt = DateTimeOffset.UtcNow,
            Snapshot = "compatibility-snapshot",
            Results =
            [
                new ModDependencyCheckResult
                {
                    GameId = gameId,
                    RootModId = modId,
                    DeclaringModId = modId,
                    Status = status,
                    Kind = kind,
                    TargetKind = ModDependencyTargetKind.Mod,
                    RawDeclaration = "fixture",
                    Source = "test",
                    Confidence = ModIdentityConfidence.Confirmed,
                    AnalysisStatus = ModDependencyAnalysisStatus.Succeeded,
                    Reason = "fixture",
                    IsProblem = false
                }
            ]
        };

    private static ModDependencyCheckResult CreateCheckResult(
        Guid gameId,
        Guid modId,
        ModDependencyCheckStatus status,
        ModDependencyKind kind) =>
        new()
        {
            GameId = gameId,
            RootModId = modId,
            DeclaringModId = modId,
            Status = status,
            Kind = kind,
            TargetKind = ModDependencyTargetKind.Mod,
            RawDeclaration = "fixture",
            Source = "test",
            Confidence = ModIdentityConfidence.Confirmed,
            AnalysisStatus = ModDependencyAnalysisStatus.Succeeded,
            Reason = "fixture",
            IsProblem = status is ModDependencyCheckStatus.Missing or ModDependencyCheckStatus.VersionMismatch
        };

    private static ModLoadOrderRecord CreateLoadOrder(Guid gameId, IReadOnlyList<Guid> modIds) =>
        new()
        {
            GameId = gameId,
            Engine = "GE",
            Status = ModLoadOrderStatus.Ordered,
            PredictedModIds = modIds,
            Snapshot = "compatibility-snapshot",
            EvaluatedAt = DateTimeOffset.UtcNow
        };

    private sealed class FixedCompatibilityRepository : IModCompatibilityRepository
    {
        public string Snapshot { get; set; } = "compatibility-snapshot";
        public ModCompatibilityRecord? SavedRecord { get; private set; }

        public Task<string> CaptureSnapshotAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Snapshot);

        public Task<ModCompatibilityRecord?> GetAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(SavedRecord);

        public Task SaveAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            ModCompatibilityRecord record,
            CancellationToken cancellationToken = default)
        {
            SavedRecord = record;
            return Task.CompletedTask;
        }
    }
}
