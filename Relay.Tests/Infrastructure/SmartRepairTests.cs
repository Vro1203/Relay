using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using System.Text.Json;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class SmartRepairTests
{
    [Fact]
    public async Task UnknownCauseProducesManualActionWithoutRepair()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var fixture = await CreateFixtureAsync(paths);
            var diagnostic = new DiagnosticEvent
            {
                Id = "unknown",
                Kind = DiagnosticProblemKind.GameLogError,
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                Source = "Player.log",
                WhatHappened = "Wystąpił nieznany błąd.",
                Cause = "Brak wystarczających dowodów.",
                Confidence = DiagnosticCauseConfidence.Unknown,
                Consequences = "Nieznany skutek.",
                PossibleSolutions = ["Sprawdź log ręcznie."]
            };

            var plan = await fixture.Service.PlanAsync(diagnostic);

            Assert.Equal(SmartRepairKind.ManualAction, plan.Kind);
            Assert.Equal(SmartRepairStatus.ManualRequired, plan.Status);
            Assert.False(plan.RequiresUserConfirmation is false);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConfirmedMissingModFileRequiresVerifiedWarehouseRecovery()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var fixture = await CreateFixtureAsync(paths);
            var diagnostic = new DiagnosticEvent
            {
                Id = "missing",
                Kind = DiagnosticProblemKind.MissingFile,
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                ModIds = [fixture.Mod.Id],
                ModNames = [fixture.Mod.Name],
                Source = "Player.log",
                WhatHappened = "Brakuje pliku moda.",
                Cause = "MECHANIZM i log wskazują ten sam brak.",
                Confidence = DiagnosticCauseConfidence.Confirmed,
                Consequences = "Mod nie może zostać poprawnie załadowany."
            };

            var plan = await fixture.Service.PlanAsync(diagnostic);
            Assert.Equal(SmartRepairKind.RedeployMod, plan.Kind);
            Assert.Equal(SmartRepairStatus.Ready, plan.Status);

            fixture.Warehouse.RecoveryAvailable = false;
            var manual = await fixture.Service.PlanAsync(diagnostic);
            Assert.Equal(SmartRepairKind.ManualAction, manual.Kind);
            Assert.Equal(SmartRepairStatus.ManualRequired, manual.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PlanRequiresUniqueModAttributionForNameOnlyEvidence()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var fixture = await CreateFixtureAsync(paths);
            fixture.ModRepository.Add(fixture.Mod with { Id = Guid.NewGuid() });
            var diagnostic = new DiagnosticEvent
            {
                Id = "ambiguous-name",
                Kind = DiagnosticProblemKind.MissingFile,
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                ModNames = [fixture.Mod.Name],
                Source = "Player.log",
                WhatHappened = "Brakuje pliku moda.",
                Cause = "Potwierdzono brak pliku, ale nie unikalny mod.",
                Confidence = DiagnosticCauseConfidence.Confirmed,
                Consequences = "Test nie używa gry."
            };

            var plan = await fixture.Service.PlanAsync(diagnostic);

            Assert.Equal(SmartRepairKind.ManualAction, plan.Kind);
            Assert.Equal(SmartRepairStatus.ManualRequired, plan.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyBlocksWhenNameOnlyAttributionBecomesAmbiguous()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var diagnostics = new DiagnosticsService(paths);
            var fixture = await CreateFixtureAsync(paths, diagnostics);
            await File.WriteAllTextAsync(fixture.Mod.ArchivePath!, "verified archive");
            var diagnostic = await diagnostics.RecordEventAsync(new DiagnosticEvent
            {
                Id = "name-only",
                Kind = DiagnosticProblemKind.MissingFile,
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                ModNames = [fixture.Mod.Name],
                Source = "Player.log",
                WhatHappened = "Brakuje pliku moda.",
                Cause = "Potwierdzono brak pliku moda.",
                Confidence = DiagnosticCauseConfidence.Confirmed,
                Consequences = "Test nie używa gry."
            });
            var plan = await fixture.Service.PlanAsync(diagnostic);
            Assert.Equal(SmartRepairStatus.Ready, plan.Status);

            fixture.ModRepository.Add(fixture.Mod with { Id = Guid.NewGuid() });
            var result = await fixture.Service.ApplyAsync(plan);

            Assert.Equal(SmartRepairStatus.Blocked, result.Status);
            Assert.Equal(0, fixture.Library.InstallAndVerifyCalls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyBlocksWhenCurrentDiagnosticConfidenceWasDowngraded()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var diagnostics = new DiagnosticsService(paths);
            var fixture = await CreateFixtureAsync(paths, diagnostics);
            await File.WriteAllTextAsync(fixture.Mod.ArchivePath!, "verified archive");
            var diagnostic = await diagnostics.RecordEventAsync(new DiagnosticEvent
            {
                Id = "unpersisted",
                Kind = DiagnosticProblemKind.MissingFile,
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                ModIds = [fixture.Mod.Id],
                ModNames = [fixture.Mod.Name],
                Source = "Player.log",
                WhatHappened = "Brakuje pliku moda.",
                Cause = "Bieżący CHECK potwierdza brak wymaganego pliku.",
                Confidence = DiagnosticCauseConfidence.Confirmed,
                Consequences = "Mod nie może zostać poprawnie załadowany."
            });
            var plan = await fixture.Service.PlanAsync(diagnostic);
            Assert.Equal(SmartRepairStatus.Ready, plan.Status);

            var downgraded = await diagnostics.RecordEventAsync(
                diagnostic with
                {
                    Confidence = DiagnosticCauseConfidence.Unknown,
                    Cause = "Bieżące dowody nie potwierdzają przyczyny."
                });
            Assert.Equal(diagnostic.Id, downgraded.Id);

            var result = await fixture.Service.ApplyAsync(plan);

            Assert.Equal(SmartRepairStatus.Blocked, result.Status);
            Assert.Contains("nie potwierdzają już", result.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, fixture.Library.InstallAndVerifyCalls);

            var reconfirmed = await diagnostics.RecordEventAsync(
                diagnostic with
                {
                    Confidence = DiagnosticCauseConfidence.Confirmed,
                    Cause = "Nowe dowody mają inne uzasadnienie."
                });
            Assert.Equal(diagnostic.Id, reconfirmed.Id);

            var stalePlan = await fixture.Service.ApplyAsync(plan);
            Assert.Equal(SmartRepairStatus.Blocked, stalePlan.Status);
            Assert.Contains("różni się", stalePlan.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, fixture.Library.InstallAndVerifyCalls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepairRetainsVerifiedArchiveBackupWhenRollbackCannotComplete()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var fixture = await CreateFixtureAsync(paths);
            await File.WriteAllTextAsync(fixture.Mod.ArchivePath!, "original archive");
            var plan = await fixture.Service.PlanAsync(fixture.Diagnostic);
            Assert.Equal(SmartRepairStatus.Ready, plan.Status);

            fixture.Warehouse.OnRestoreArchive = (_, mod) =>
            {
                File.Delete(mod.ArchivePath!);
                Directory.CreateDirectory(mod.ArchivePath!);
            };

            var result = await fixture.Service.ApplyAsync(plan);
            var recoveryDirectory = Path.Combine(
                paths.BackupsDirectory,
                "SmartRepair",
                fixture.Game.Id.ToString("N"));
            var recoveryCopies = Directory.GetFiles(recoveryDirectory);

            Assert.Equal(SmartRepairStatus.Failed, result.Status);
            Assert.False(result.Completed);
            Assert.Contains("ROLLBACK jest niepełny", result.Description, StringComparison.OrdinalIgnoreCase);
            var recoveryCopy = Assert.Single(recoveryCopies);
            Assert.Equal("original archive", await File.ReadAllTextAsync(recoveryCopy));
            Assert.Contains(recoveryCopy, result.FailureReason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepairIgnoresUnrelatedDeploymentIssuesDuringVerification()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var fixture = await CreateFixtureAsync(paths);
            await File.WriteAllTextAsync(fixture.Mod.ArchivePath!, "verified archive");
            fixture.Library.VerificationIssues =
            [
                new BackgroundVerificationIssue
                {
                    GameId = fixture.Game.Id,
                    GameName = fixture.Game.Name,
                    ModId = Guid.NewGuid(),
                    ModName = "Unrelated mod",
                    Code = "UnrelatedDeploymentIssue",
                    Path = "unrelated.dll",
                    Description = "An unrelated mod has a deployment issue."
                }
            ];
            var plan = new SmartRepairPlan
            {
                Id = Guid.NewGuid(),
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                ModId = fixture.Mod.Id,
                ModName = fixture.Mod.Name,
                DiagnosticId = fixture.Diagnostic.Id,
                Kind = SmartRepairKind.RedeployMod,
                Status = SmartRepairStatus.Ready,
                Reason = fixture.Diagnostic.Cause,
                Consequences = "Test repair is isolated.",
                CanRollback = true
            };

            var result = await fixture.Service.ApplyAsync(plan);

            Assert.True(result.Completed);
            Assert.Equal(SmartRepairStatus.Completed, result.Status);
            Assert.Equal(1, fixture.Library.InstallAndVerifyCalls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RunningGameBlocksRepairAndRecordsHistory()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var fixture = await CreateFixtureAsync(paths);
            fixture.Running.IsRunning = true;
            var plan = new SmartRepairPlan
            {
                Id = Guid.NewGuid(),
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                ModId = fixture.Mod.Id,
                ModName = fixture.Mod.Name,
                DiagnosticId = fixture.Diagnostic.Id,
                Kind = SmartRepairKind.RedeployMod,
                Status = SmartRepairStatus.Ready,
                Reason = fixture.Diagnostic.Cause,
                Consequences = "Zablokowane podczas gry.",
                CanRollback = true
            };

            var result = await fixture.Service.ApplyAsync(plan);

            Assert.False(result.Completed);
            Assert.Equal(SmartRepairStatus.Blocked, result.Status);
            Assert.Contains("Gra jest uruchomiona", result.Description);
            Assert.Single(await fixture.Service.GetHistoryAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CorruptHistoryPathsAreNotPresentedAsEmpty()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var fixture = await CreateFixtureAsync(paths);
            fixture.Running.IsRunning = true;
            var plan = new SmartRepairPlan
            {
                Id = Guid.NewGuid(),
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                ModId = fixture.Mod.Id,
                ModName = fixture.Mod.Name,
                DiagnosticId = fixture.Diagnostic.Id,
                Kind = SmartRepairKind.RedeployMod,
                Status = SmartRepairStatus.Ready,
                Reason = fixture.Diagnostic.Cause,
                Consequences = "Zablokowane podczas gry.",
                CanRollback = true
            };

            var blocked = await fixture.Service.ApplyAsync(plan);
            Assert.Equal(SmartRepairStatus.Blocked, blocked.Status);

            await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE SmartRepairHistory
                    SET VerifiedPathsJson = 'not-json'
                    WHERE PlanId = $planId;
                    """;
                command.Parameters.AddWithValue("$planId", plan.Id.ToString("D"));
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            await Assert.ThrowsAsync<JsonException>(() => fixture.Service.GetHistoryAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UnknownMissingFileIsManualOnly()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = await InitializeAsync(root);
            var fixture = await CreateFixtureAsync(paths);
            var diagnostic = new DiagnosticEvent
            {
                Id = "unknown-missing",
                Kind = DiagnosticProblemKind.MissingFile,
                GameId = fixture.Game.Id,
                GameName = fixture.Game.Name,
                ModIds = [fixture.Mod.Id],
                ModNames = [fixture.Mod.Name],
                Source = "Player.log",
                WhatHappened = "Możliwe braki plików.",
                Cause = "Wpis nie podaje dokładnego pliku ani potwierdzonego źródła.",
                Confidence = DiagnosticCauseConfidence.Unknown,
                Consequences = "Zakres problemu nie jest znany."
            };

            var plan = await fixture.Service.PlanAsync(diagnostic);

            Assert.Equal(SmartRepairKind.ManualAction, plan.Kind);
            Assert.Equal(SmartRepairStatus.ManualRequired, plan.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<Fixture> CreateFixtureAsync(
        AppDataPaths paths,
        IDiagnosticsService? diagnostics = null)
    {
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        var game = new Game
        {
            Id = Guid.NewGuid(),
            Name = "Fixture",
            InstallPath = Path.Combine(paths.RootDirectory, "Fixture")
        };
        var mod = new Mod
        {
            Id = Guid.NewGuid(),
            GameId = game.Id,
            Name = "Fixture Mod",
            Status = "AKTYWNY",
            ArchivePath = Path.Combine(paths.RootDirectory, "fixture.zip")
        };
        var games = new StubGameRepository([game]);
        var mods = new StubModRepository([mod]);
        var warehouse = new StubWarehouse { RecoveryAvailable = true };
        var running = new StubRunningGameDetector();
        var operations = new StubOperationState();
        var library = new StubLibrary();
        var shield = new StubShield();
        diagnostics ??= new DiagnosticsService(paths);
        var fixtureDiagnostic = await diagnostics.RecordEventAsync(new DiagnosticEvent
        {
            Id = "fixture-input",
            Kind = DiagnosticProblemKind.MissingFile,
            GameId = game.Id,
            GameName = game.Name,
            ModIds = [mod.Id],
            ModNames = [mod.Name],
            Source = "Fixture.log",
            WhatHappened = "Brakuje pliku moda.",
            Cause = "Kontrolowany, potwierdzony problem pliku.",
            Confidence = DiagnosticCauseConfidence.Confirmed,
            Consequences = "Test nie używa gry."
        });
        var service = new SmartRepairService(
            paths,
            games,
            mods,
            library,
            warehouse,
            shield,
            running,
            operations,
            diagnostics);
        return new Fixture(paths, game, mod, warehouse, running, library, shield, mods, service, fixtureDiagnostic);
    }

    private sealed record Fixture(
        AppDataPaths Paths,
        Game Game,
        Mod Mod,
        StubWarehouse Warehouse,
        StubRunningGameDetector Running,
        StubLibrary Library,
        StubShield Shield,
        StubModRepository ModRepository,
        SmartRepairService Service,
        DiagnosticEvent Diagnostic);

    private sealed class StubGameRepository(IReadOnlyList<Game> games) : IGameRepository
    {
        public Task<IReadOnlyList<Game>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(games);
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

    private sealed class StubModRepository(IReadOnlyList<Mod> mods) : IModRepository
    {
        private readonly List<Mod> _mods = mods.ToList();

        public void Add(Mod mod) => _mods.Add(mod);

        public Task<IReadOnlyList<Mod>> GetByGameAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_mods.Where(mod => mod.GameId == gameId).ToArray() as IReadOnlyList<Mod>);
        public Task UpsertAsync(Mod mod, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class StubWarehouse : IModWarehouseService
    {
        public bool RecoveryAvailable { get; set; }
        public Action<Game, Mod>? OnRestoreArchive { get; set; }
        public string ModsDirectory => Path.GetTempPath();
        public string EnsureGameFolder(Game game) => Path.GetTempPath();
        public string EnsureModFolder(Game game, Mod mod) => Path.GetTempPath();
        public Task<string> StoreArchiveAsync(Game game, Mod mod, string sourceArchivePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(sourceArchivePath);
        public Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyArchivesAsync(
            Game game,
            IReadOnlyCollection<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BackgroundVerificationIssue>>([]);
        public Task RestoreArchiveAsync(Game game, Mod mod, CancellationToken cancellationToken = default)
        {
            OnRestoreArchive?.Invoke(game, mod);
            return Task.CompletedTask;
        }
        public Task<bool> VerifyRecoveryCopyAsync(
            Game game,
            Mod mod,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(RecoveryAvailable);
        public Task RemoveArchiveAsync(Game game, Mod mod, string archivePath, string expectedSha256, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public void DeleteMod(Game game, Mod mod) { }
        public ModWarehouseDeletion? StageDeleteMod(Game game, Mod mod) => null;
        public void RestoreStagedModDeletion(ModWarehouseDeletion deletion) { }
        public ModWarehouseCommitResult CommitStagedModDeletion(ModWarehouseDeletion deletion) =>
            new(null);
        public Task<IReadOnlyDictionary<Guid, string>> MigrateAsync(
            IReadOnlyCollection<Game> games,
            IReadOnlyCollection<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
    }

    private sealed class StubRunningGameDetector : IRunningGameDetector
    {
        public bool IsRunning { get; set; }
        public Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default) =>
            Task.FromResult(IsRunning);
    }

    private sealed class StubOperationState : IGameOperationState
    {
        public IDisposable BeginOperation(Guid gameId) => new StubDisposable();
        public bool TryBeginOperation(Guid gameId, out IDisposable? operation)
        {
            operation = new StubDisposable();
            return true;
        }
        public bool TryBeginVerification(Guid gameId, CancellationToken cancellationToken, out IGameVerificationLease? verification)
        {
            verification = null;
            return false;
        }
        public bool IsOperationInProgress(Guid gameId) => false;
        public bool TryGetVerificationVersion(Guid gameId, out long version)
        {
            version = 0;
            return false;
        }
        public bool IsVerificationVersionCurrent(Guid gameId, long version) => true;
        private sealed class StubDisposable : IDisposable { public void Dispose() { } }
    }

    private sealed class StubShield : IRelayShieldService
    {
        public string ScanStatus { get; set; } = "CLEAN";
        public event EventHandler<RelayShieldProgress>? ProgressChanged;
        public void ReportProgress(int percent, string phase, string description) =>
            ProgressChanged?.Invoke(this, new RelayShieldProgress(percent, phase, description));
        public Task<RelayShieldStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RelayShieldStatus { IsAvailable = true });
        public Task<RelayShieldScanResult> ScanAsync(
            string path,
            CancellationToken cancellationToken = default,
            Guid? gameId = null,
            Guid? modId = null) =>
            Task.FromResult(new RelayShieldScanResult
            {
                TargetPath = path,
                TargetName = Path.GetFileName(path),
                Status = ScanStatus,
                ExitCode = 0,
                Output = "Controlled clean fixture.",
                Sha256 = new string('0', 64)
            });
        public Task<IReadOnlyList<RelayShieldScanResult>> GetHistoryAsync(
            int limit = 100,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RelayShieldScanResult>>([]);
    }

    private sealed class StubLibrary : IModLibraryService
    {
        public IReadOnlyList<BackgroundVerificationIssue> VerificationIssues { get; set; } = [];
        public int InstallAndVerifyCalls { get; private set; }

        public Task<ModVerificationResult> VerifyAsync(Mod mod, string installPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModVerificationResult { IsHealthy = true, ErrorMessage = null, RepairedPaths = [] });
        public Task<ModIdentity> AnalyzeIdentityAsync(Game game, Mod mod, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public bool IsIdentityCurrent(Mod mod) => true;
        public Task<ModDeploymentVerificationResult> VerifyDeploymentStateAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDeploymentVerificationResult
            {
                Issues = VerificationIssues,
                RequiredBackupPaths = []
            });
        public Task<ModDeploymentRecoveryResult> RecoverOrphanedDeploymentAsync(
            Game game,
            Guid orphanModId,
            string destinationPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDeploymentRecoveryResult { Completed = true, Description = "Fixture." });
        public Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverInterruptedInstallsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModInstallRecoveryResult>>([]);
        public Task<ModImportResult> ImportAsync(Guid gameId, string gameName, string installPath, string archivePath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ModImportResult> ImportLoaderPackageAsync(Guid gameId, string gameName, string installPath, string archivePath, Guid modId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ModImportResult> PrepareUpdateArchiveAsync(Game game, Mod existingMod, string archivePath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public string FindPakDirectory(string installPath) => installPath;
        public string FindGodotModDirectory(string installPath) => installPath;
        public string FindUnityModDirectory(string installPath) => installPath;
        public GodotModLoaderStatus DetectGodotModLoader(string installPath) => GodotModLoaderStatus.BrakPotwierdzenia;
        public BepInExInstallation DetectBepInEx(string installPath, string? executablePath = null) =>
            new BepInExInstallation { IsInstalled = true };
        public Task<ModImportResult> InstallAsync(Mod mod, string installPath, string? targetDirectory = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = mod.ArchivePath ?? string.Empty,
                ArchiveSize = 1,
                Format = "ZIP",
                ModType = mod.ModType,
                Status = "AKTYWNY",
                CopiedFiles = [],
                BackupFiles = []
            });
        public async Task<ModImportResult> InstallAndVerifyAsync(
            Mod mod,
            string installPath,
            Func<CancellationToken, Task> verifyBeforeCommit,
            CancellationToken cancellationToken = default)
        {
            InstallAndVerifyCalls++;
            var result = await InstallAsync(mod, installPath, cancellationToken: cancellationToken);
            await verifyBeforeCommit(cancellationToken);
            return result;
        }
        public Task<ModImportResult> InstallManagedLoaderAsync(Mod mod, string installPath, IReadOnlyCollection<string> confirmedExistingFiles, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ModImportResult> DisableAsync(Mod mod, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ModImportResult> WithdrawForSafeScanAsync(Mod mod, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"relay-smart-repair-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<AppDataPaths> InitializeAsync(string root)
    {
        var paths = new AppDataPaths(root);
        await new SqliteDatabaseInitializer(paths).InitializeAsync();
        return paths;
    }
}
