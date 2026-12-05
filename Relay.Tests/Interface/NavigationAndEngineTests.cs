using Avalonia;
using Avalonia.Media;
using Relay.App.Controls;
using Relay.App.Services;
using Relay.App.ViewModels;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using Xunit;

namespace Relay.Tests.Interface;

public sealed class NavigationAndEngineTests
{
    [Fact]
    public async Task VirusScan_MonitorsLegacyArchiveOutsideWarehouse()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var folder = Path.Combine(root, "legacy");
            Directory.CreateDirectory(folder);
            var archive = Path.Combine(folder, "mod.zip");
            await File.WriteAllTextAsync(archive, "clean");
            var game = new GameCardViewModel(new Game { Name = "Game", InstallPath = root });
            var mod = new Mod { GameId = game.Id, Name = "Mod", ArchivePath = archive };
            var repository = new StubModRepository();
            repository.Mods.Add(mod);
            var results = new ModShieldResults(paths);
            await results.RecordAsync(mod, new RelayShieldScanResult
            {
                TargetPath = archive,
                TargetName = "mod.zip",
                Status = "CLEAN",
                ExitCode = 0,
                Output = string.Empty,
                Sha256 = Convert.ToHexString(SHA256.HashData("clean"u8)).ToLowerInvariant()
            }, null);
            viewModel = CreateViewModel(modRepository: repository, modShieldResults: results,
                modWarehouse: new ModWarehouseService(paths));
            viewModel.SelectedGame = game;
            await WaitUntilAsync(() => viewModel.VirusScanProgressText == "100%", TimeSpan.FromSeconds(5));
            await File.WriteAllTextAsync(archive, "other");
            await WaitUntilAsync(() => viewModel.VirusScanStatus == "BRAK DANYCH", TimeSpan.FromSeconds(5));
            Assert.False(viewModel.HasVirusScanData);
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VirusScan_RecalculatesWhenWarehouseFilesChange()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var folder = Path.Combine(paths.ModsDirectory, "game", "mod");
            Directory.CreateDirectory(folder);
            var archive = Path.Combine(folder, "mod.zip");
            await File.WriteAllTextAsync(archive, "clean");
            var game = new GameCardViewModel(new Game { Name = "Game", InstallPath = root });
            var mod = new Mod { GameId = game.Id, Name = "Mod", ArchivePath = archive };
            var repository = new StubModRepository();
            repository.Mods.Add(mod);
            var results = new ModShieldResults(paths);
            await results.RecordAsync(mod, new RelayShieldScanResult
            {
                TargetPath = archive,
                TargetName = "mod.zip",
                Status = "CLEAN",
                ExitCode = 0,
                Output = string.Empty,
                Sha256 = Convert.ToHexString(SHA256.HashData("clean"u8)).ToLowerInvariant()
            }, null);
            viewModel = CreateViewModel(modRepository: repository, modShieldResults: results,
                modWarehouse: new ModWarehouseService(paths));
            viewModel.SelectedGame = game;
            await WaitUntilAsync(() => viewModel.VirusScanProgressText == "100%", TimeSpan.FromSeconds(5));

            var secondFolder = Path.Combine(paths.ModsDirectory, "game", "second");
            Directory.CreateDirectory(secondFolder);
            var second = new Mod { GameId = game.Id, Name = "Second", ArchivePath = Path.Combine(secondFolder, "new.zip") };
            repository.Mods.Add(second);
            await File.WriteAllTextAsync(second.ArchivePath!, "new");
            await WaitUntilAsync(() => viewModel.VirusScanProgressText == "50%", TimeSpan.FromSeconds(5));
            repository.Mods.Remove(second);
            File.Delete(second.ArchivePath!);
            await WaitUntilAsync(() => viewModel.VirusScanProgressText == "100%", TimeSpan.FromSeconds(5));
            await File.WriteAllTextAsync(archive, "other");
            await WaitUntilAsync(() => viewModel.VirusScanStatus == "BRAK DANYCH", TimeSpan.FromSeconds(5));
            Assert.False(viewModel.HasVirusScanData);
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VirusScan_LoadsSelectedGameAndIgnoresLateResultsFromPreviousGame()
    {
        var first = new GameCardViewModel(new Game { Name = "First", InstallPath = Path.GetTempPath() });
        var second = new GameCardViewModel(new Game { Name = "Second", InstallPath = Path.GetTempPath() });
        var empty = new GameCardViewModel(new Game { Name = "Empty", InstallPath = Path.GetTempPath() });
        var results = new StubModShieldResults(first.Id, second.Id);
        var viewModel = CreateViewModel(modRepository: new StubModRepository(), modShieldResults: results);

        Assert.Equal("BRAK DANYCH", viewModel.VirusScanProgressText);
        viewModel.SelectedGame = first;
        await results.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.SelectedGame = second;
        await WaitUntilAsync(() => viewModel.VirusScanProgressText == "50%", TimeSpan.FromSeconds(2));
        Assert.Equal(Color.Parse("#FF4F58"), Assert.IsType<SolidColorBrush>(viewModel.VirusScanRingBrush).Color);
        results.FirstResult.SetResult(new ModShieldSummary(1, 1, 0, 0, 0));
        await Task.Delay(50);
        Assert.Equal("50%", viewModel.VirusScanProgressText);

        viewModel.SelectedGame = empty;
        await WaitUntilAsync(() => viewModel.VirusScanStatus == "BRAK DANYCH", TimeSpan.FromSeconds(2));
        Assert.False(viewModel.HasVirusScanData);
        Assert.Equal("BRAK DANYCH", viewModel.VirusScanProgressText);
        viewModel.StopModScanMonitor();
    }

    [Theory]
    [InlineData("AKTYWNY", true, false, false)]
    [InlineData("NIEZAINSTALOWANY", false, true, false)]
    [InlineData("INSTALOWANIE", false, true, false)]
    [InlineData("WYŁĄCZONY", false, false, true)]
    [InlineData("BŁĄD", false, false, true)]
    public void ModCardIcon_FollowsStatusAndUpdates(string status, bool ready, bool download, bool repair)
    {
        var card = new ModCardViewModel(new Mod { GameId = Guid.NewGuid(), Name = "Fixture", Status = "AKTYWNY" });
        var changes = new List<string?>();
        card.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        card.Status = status;
        Assert.Equal(ready, card.HasReadyIcon);
        Assert.Equal(download, card.HasDownloadIcon);
        Assert.Equal(repair, card.HasRepairIcon);
        card.IsGameRunning = true;
        Assert.Equal(ready, card.HasReadyIcon);
        if (status != "AKTYWNY")
        {
            Assert.Contains(nameof(card.HasReadyIcon), changes);
            Assert.Contains(nameof(card.HasDownloadIcon), changes);
            Assert.Contains(nameof(card.HasRepairIcon), changes);
        }
    }

    [Fact]
    public async Task GameArtwork_TracksSelectedGameAndCancelsOnNavigation()
    {
        var artwork = new PendingArtworkService();
        var viewModel = CreateViewModel(gameArtwork: artwork);
        var first = new GameCardViewModel(new Game
        {
            Name = "First", InstallPath = Path.GetTempPath(), Platform = "Steam", SourceAppId = "1", EngineStatus = "UE"
        });
        var second = new GameCardViewModel(new Game
        {
            Name = "Second", InstallPath = Path.GetTempPath(), Platform = "Steam", SourceAppId = "2", EngineStatus = "UE"
        });
        viewModel.Games.Add(first);
        viewModel.Games.Add(second);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(first);
        Assert.Equal("1", Assert.Single(artwork.Requests).Id);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(second);
        Assert.True(artwork.Requests[0].Token.IsCancellationRequested);
        Assert.Equal("2", artwork.Requests[1].Id);
        viewModel.CloseModLibraryCommand.Execute(null);
        Assert.True(artwork.Requests[1].Token.IsCancellationRequested);
        Assert.Null(viewModel.GameArtworkImage);
        viewModel.GoBackCommand.Execute(null);
        Assert.Equal("2", artwork.Requests[2].Id);
        viewModel.StopGameArtwork();
        Assert.True(artwork.Requests[2].Token.IsCancellationRequested);
        artwork.Complete();
    }

    [Fact]
    public async Task ReverifyActiveMods_DoesNotActivateDisabledMods()
    {
        var repository = new StubModRepository();
        var service = new StubModLibraryService();
        var viewModel = CreateViewModel(modRepository: repository, modLibraryService: service);
        var game = new GameCardViewModel(new Game
        {
            Name = "Fixture",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "UE"
        });
        viewModel.Games.Add(game);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);

        var active = new ModCardViewModel(new Mod
        {
            GameId = game.Id,
            Name = "Active",
            Status = "AKTYWNY",
            ArchivePath = Path.GetTempFileName()
        });
        var disabled = new ModCardViewModel(new Mod
        {
            GameId = game.Id,
            Name = "Disabled",
            Status = "WYŁĄCZONY",
            ArchivePath = Path.GetTempFileName()
        });
        viewModel.ModLibraryItems.Add(active);
        viewModel.ModLibraryItems.Add(disabled);

        await viewModel.ReverifyActiveModsCommand.ExecuteAsync(null);

        Assert.Equal("AKTYWNY", active.Status);
        Assert.Equal("WYŁĄCZONY", disabled.Status);
    }

    [Fact]
    public async Task ReverifyActiveMods_SurfacesFailureBeforeDependencyEvaluation()
    {
        var repository = new StubModRepository();
        var library = new StubModLibraryService { VerificationFailure = new IOException("Testowy błąd odczytu wdrożenia.") };
        var viewModel = CreateViewModel(modRepository: repository, modLibraryService: library);
        var game = new GameCardViewModel(new Game
        {
            Name = "Fixture", InstallPath = Path.GetTempPath(), EngineStatus = "GE"
        });
        await repository.UpsertAsync(new Mod { GameId = game.Id, Name = "Active mod", Status = "AKTYWNY" });
        viewModel.Games.Add(game);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);
        Assert.Equal(game.Id, viewModel.SelectedGame?.Id);

        await viewModel.ReverifyActiveModsCommand.ExecuteAsync(null);

        Assert.Equal(RelayEngineState.Error, viewModel.EngineState);
        Assert.Equal("BŁĄD CHECK", viewModel.EngineTitle);
    }

    [Fact]
    public async Task CheckActiveLoadOrder_ShowsIssueAndKeepsLoaderSortingDisabled()
    {
        var repository = new StubModRepository();
        var orderService = new StubModLoadOrderService();
        var viewModel = CreateViewModel(
            modRepository: repository,
            modLoadOrderService: orderService);
        var game = new GameCardViewModel(new Game
        {
            Id = Guid.NewGuid(),
            Name = "Godot fixture",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "GE"
        });
        var first = new Mod
        {
            GameId = game.Id,
            Name = "First active",
            Status = "AKTYWNY"
        };
        var second = new Mod
        {
            GameId = game.Id,
            Name = "Second active",
            Status = "AKTYWNY"
        };
        repository.Mods.AddRange([first, second]);
        viewModel.Games.Add(game);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);
        orderService.Result = new ModLoadOrderRecord
        {
            GameId = game.Id,
            Engine = "GE",
            Status = ModLoadOrderStatus.Cyclic,
            UnorderedModIds = [first.Id, second.Id],
            Issues =
            [
                new ModLoadOrderIssue
                {
                    Id = "cycle",
                    Kind = ModLoadOrderIssueKind.DependencyCycle,
                    ModIds = [first.Id, second.Id],
                    ModNames = [first.Name, second.Name],
                    Reason = "Wykryto cykliczną zależność.",
                    Action = "Sprawdź deklaracje."
                }
            ],
            Snapshot = "snapshot",
            EvaluatedAt = DateTimeOffset.UtcNow
        };

        await viewModel.CheckActiveLoadOrderCommand.ExecuteAsync(null);

        Assert.Equal(game.Id, orderService.RefreshedGameId);
        Assert.True(viewModel.IsLoadOrderModalOpen);
        Assert.Equal("Wykryto niezgodność", viewModel.LoadOrderResultTitle);
        Assert.Equal(["First active", "Second active"], viewModel.LoadOrderModalMods.Select(item => item.Name));
        Assert.False(viewModel.CanApplyLoadOrder);

        viewModel.CloseModalCommand.Execute(null);
        Assert.False(viewModel.IsLoadOrderModalOpen);
    }

    [Fact]
    public async Task ReverifyActiveMods_IncludesManagedLoaderWithoutShowingItAsAModCard()
    {
        var repository = new StubModRepository();
        var service = new StubModLibraryService();
        var viewModel = CreateViewModel(modRepository: repository, modLibraryService: service);
        var game = new GameCardViewModel(new Game
        {
            Name = "Unity fixture",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "UN"
        });
        var regularMod = new Mod
        {
            GameId = game.Id,
            Name = "Regular mod",
            ModType = "BepInEx Mod",
            Status = "AKTYWNY"
        };
        var managedLoader = new Mod
        {
            GameId = game.Id,
            Name = "BepInEx (Relay)",
            ModType = "Relay Managed Loader: BepInEx",
            Status = "AKTYWNY"
        };
        await repository.UpsertAsync(regularMod);
        await repository.UpsertAsync(managedLoader);
        viewModel.Games.Add(game);

        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);
        Assert.Single(viewModel.ModLibraryItems);

        await viewModel.ReverifyActiveModsCommand.ExecuteAsync(null);

        Assert.Equal(
            new[] { regularMod.Id, managedLoader.Id }.Order(),
            service.VerifiedModIds.Order());
    }

    [Fact]
    public async Task ReverifyActiveMods_ChecksAllModsAndNotifiesOnlyForActiveDependencyProblems()
    {
        var repository = new StubModRepository();
        var active = new Mod
        {
            GameId = Guid.NewGuid(),
            Name = "Active source",
            Status = "AKTYWNY"
        };
        var disabled = new Mod
        {
            GameId = active.GameId,
            Name = "Disabled source",
            Status = "WYŁĄCZONY"
        };
        await repository.UpsertAsync(active);
        await repository.UpsertAsync(disabled);
        var dependencyCheck = new StubModDependencyCheckService
        {
            Results =
            [
                DependencyRecord(active.GameId, active.Id, ModDependencyCheckStatus.Missing),
                DependencyRecord(active.GameId, disabled.Id, ModDependencyCheckStatus.Missing)
            ]
        };
        var viewModel = CreateViewModel(
            modRepository: repository,
            modLibraryService: new StubModLibraryService(),
            modDependencyCheckService: dependencyCheck);
        var game = new GameCardViewModel(new Game
        {
            Id = active.GameId,
            Name = "Dependency fixture",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "UN"
        });
        viewModel.Games.Add(game);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);

        await viewModel.ReverifyActiveModsCommand.ExecuteAsync(null);

        Assert.Equal(new[] { active.Id, disabled.Id }, dependencyCheck.CheckedMods.Select(mod => mod.Id));
        var notification = Assert.Single(viewModel.Notifications);
        Assert.Equal(active.Id, notification.VerificationModId);
        Assert.Equal("DependencyCheck", notification.VerificationCode);
        Assert.Equal("PROBLEM ZALEŻNOŚCI", viewModel.EngineTitle);
        Assert.Equal("ERROR", viewModel.EngineStateLabel);

        await viewModel.ReverifyActiveModsCommand.ExecuteAsync(null);
        Assert.Single(viewModel.Notifications);
        dependencyCheck.Results = [DependencyRecord(active.GameId, active.Id, ModDependencyCheckStatus.Disabled)];
        await viewModel.ReverifyActiveModsCommand.ExecuteAsync(null);
        Assert.Equal(2, viewModel.Notifications.Count);
        dependencyCheck.Results = [];
        await viewModel.ReverifyActiveModsCommand.ExecuteAsync(null);
        dependencyCheck.Results = [DependencyRecord(active.GameId, active.Id, ModDependencyCheckStatus.Missing)];
        await viewModel.ReverifyActiveModsCommand.ExecuteAsync(null);
        Assert.Equal(3, viewModel.Notifications.Count);
    }

    [Fact]
    public async Task DependencyNotification_DetailsAndOkPreserveTheActiveProblem()
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var record = DependencyRecord(gameId, modId, ModDependencyCheckStatus.Missing);
        var notification = new DependencyNotification
        {
            Id = "fixture",
            GameId = gameId,
            ModId = modId,
            GameName = "Fixture Game",
            ModName = "Fixture Mod",
            Severity = DependencyNotificationSeverity.High,
            Result = record.Results[0] with { RequiredVersion = "1.2.3" },
            IsActive = true,
            IsRead = false,
            FirstSeenAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var store = new StubDependencyNotificationService(notification);
        var viewModel = CreateViewModel(dependencyNotifications: store);
        await viewModel.InitializeAsync();
        var item = Assert.Single(viewModel.Notifications);
        Assert.Contains("Fixture Game", item.Message);
        Assert.Contains("Fixture Mod", item.Message);
        Assert.DoesNotContain("1.2.3", item.Message);
        Assert.Equal(1, viewModel.UnreadNotificationCount);

        viewModel.SelectNotificationCommand.Execute(item);
        Assert.Equal(1, viewModel.UnreadNotificationCount);
        viewModel.ShowDependencyDetailsCommand.Execute(null);
        Assert.True(viewModel.IsDependencyDetailsExpanded);
        Assert.Contains("Źródło: test", viewModel.SelectedNotification!.DependencyDetails);
        Assert.Contains("Źródło oceny: DEPENDENCY CHECK", viewModel.SelectedNotification.DiagnosticDetails);
        Assert.Contains("Wymagana wersja: 1.2.3", viewModel.SelectedNotification.DependencyDetails);
        var historical = item with { Dependency = notification with { IsActive = false } };
        Assert.StartsWith("Wcześniejsze zgłoszenie:", historical.WhatHappened);
        Assert.Contains("Ważność: wysoka", historical.UsefulInformation);
        await viewModel.AcknowledgeDependencyNotificationCommand.ExecuteAsync(null);

        var acknowledged = Assert.Single(viewModel.Notifications);
        Assert.True(acknowledged.IsRead);
        Assert.True(acknowledged.Dependency!.IsActive);
        Assert.Equal(0, viewModel.UnreadNotificationCount);
        Assert.Null(viewModel.SelectedNotification);
    }

    [Fact]
    public async Task IgnoreNotification_MarksOnlyTheChosenEntryReadWithoutRemovingOrOpeningIt()
    {
        var viewModel = CreateViewModel();
        var first = new RelayNotification("Zagrożenie", "Defender zgłosił problem.", DateTimeOffset.UtcNow,
            CanRestore: true, IsVirusNotification: true);
        var second = first with { };
        viewModel.Notifications.Add(first);
        viewModel.Notifications.Add(second);
        viewModel.EngineState = RelayEngineState.Error;

        await viewModel.IgnoreNotificationCommand.ExecuteAsync(first);

        Assert.Equal(2, viewModel.Notifications.Count);
        Assert.True(viewModel.Notifications[0].IsRead);
        Assert.False(viewModel.Notifications[1].IsRead);
        Assert.True(viewModel.Notifications[0].CanRestore);
        Assert.Equal(1, viewModel.UnreadNotificationCount);
        Assert.Null(viewModel.SelectedNotification);
        Assert.Equal(RelayEngineState.Error, viewModel.EngineState);
    }

    [Fact]
    public async Task IgnoreDependencyNotification_PersistsReadStateWithoutResolvingTheProblem()
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var notification = new DependencyNotification
        {
            Id = "ignored-fixture",
            GameId = gameId,
            ModId = modId,
            GameName = "Fixture Game",
            ModName = "Fixture Mod",
            Severity = DependencyNotificationSeverity.High,
            Result = DependencyRecord(gameId, modId, ModDependencyCheckStatus.Missing).Results[0],
            IsActive = true,
            IsRead = false,
            FirstSeenAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var store = new StubDependencyNotificationService(notification);
        var viewModel = CreateViewModel(dependencyNotifications: store);
        await viewModel.InitializeAsync();
        await viewModel.IgnoreNotificationCommand.ExecuteAsync(Assert.Single(viewModel.Notifications));

        var reopened = CreateViewModel(dependencyNotifications: store);
        await reopened.InitializeAsync();
        var saved = Assert.Single(reopened.Notifications);
        Assert.True(saved.IsRead);
        Assert.True(saved.Dependency!.IsActive);
        Assert.Equal(ModDependencyCheckStatus.Missing, saved.Dependency.Result!.Status);
        Assert.Null(viewModel.SelectedNotification);
    }

    [Fact]
    public void NotificationPresentation_SeparatesUsefulFactsFromDiagnosticsWithoutInventingEvidence()
    {
        var virus = new RelayNotification("SHIELD", "Wykryto podejrzany mod.", DateTimeOffset.UtcNow,
            ModName: "Fixture Mod", Severity: "High", DefenderAction: "Quarantined",
            Reason: "Powód z raportu", ThreatNames: "Fixture threat", Sha256: "fixture-hash",
            CanRestore: true, IsVirusNotification: true);
        Assert.Equal("Wykryto podejrzany mod.", virus.WhatHappened);
        Assert.Contains("Nie uruchamiaj ani nie przywracaj", virus.RecommendedAction);
        Assert.Contains("Powód z raportu", virus.UsefulInformation);
        Assert.DoesNotContain("fixture-hash", virus.UsefulInformation);
        Assert.Contains("Źródło:", virus.DiagnosticDetails);
        Assert.Contains("fixture-hash", virus.DiagnosticDetails);

        var noEvidence = virus with { Reason = "Nie podano w komunikacie Defendera", CanRestore = false };
        Assert.Contains("Nie podano", noEvidence.UsefulInformation);
        Assert.DoesNotContain("Defender zgłosił przeniesienie do kwarantanny", noEvidence.UsefulInformation);
        var compilation = new RelayNotification("Błąd kompilacji", "Nie udało się skompilować pliku.", DateTimeOffset.UtcNow);
        Assert.Equal(compilation.Message, compilation.WhatHappened);
        Assert.DoesNotContain("Defender", compilation.UsefulInformation);
        Assert.Contains("Źródło: zgłoszenie aplikacji Relay.", compilation.DiagnosticDetails);
    }

    [Fact]
    public async Task InstallMod_RequiresLoaderConsentAndThenExactFileReplacementConsent()
    {
        var repository = new StubModRepository();
        var gameId = Guid.NewGuid();
        var mod = new Mod
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            Name = "BepInEx plugin",
            ModType = "BepInEx Mod",
            ArchivePath = Path.Combine(Path.GetTempPath(), "fixture.zip")
        };
        await repository.UpsertAsync(mod);
        var existingFile = Path.Combine(Path.GetTempPath(), "winhttp.dll");
        var loaderService = new StubModLoaderService
        {
            PreparationResult = new ModLoaderPreparationResult
            {
                IsLoaderMod = true,
                Plan = new ModLoaderInstallPlan
                {
                    GameId = gameId,
                    ModId = mod.Id,
                    Loader = ManagedModLoader.BepInEx,
                    Version = "5.4.0",
                    AssetName = "BepInEx_win_x64.zip",
                    AssetUrl = "https://github.com/BepInEx/BepInEx/releases/download/v5.4.0/BepInEx.zip",
                    AssetSha256 = new string('a', 64),
                    AssetSize = 10,
                    Runtime = "Mono",
                    Architecture = "x64",
                    UnityVersion = "2022.3",
                    IsPrerelease = false,
                    ReplacesExistingLoader = false
                },
                ErrorMessage = null
            },
            InstallResult = new ModLoaderInstallResult
            {
                IsInstalled = false,
                RequiresFileReplacementConfirmation = true,
                ExistingFiles = [existingFile],
                ErrorMessage = "Confirm replacement."
            }
        };
        var viewModel = CreateViewModel(
            modRepository: repository,
            modLibraryService: new StubModLibraryService(),
            modLoaderService: loaderService);
        var game = new GameCardViewModel(new Game
        {
            Id = gameId,
            Name = "Unity fixture",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "UN"
        });
        viewModel.Games.Add(game);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);
        var modCard = Assert.Single(viewModel.ModLibraryItems);

        await viewModel.InstallModCommand.ExecuteAsync(modCard);
        Assert.True(viewModel.IsLoaderConfirmationOpen);
        Assert.Equal(0, loaderService.InstallCalls);

        await viewModel.ConfirmLoaderInstallCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsLoaderConfirmationOpen);
        Assert.True(viewModel.IsLoaderReplacementConfirmation);
        Assert.Equal(existingFile, viewModel.LoaderExistingFilesText);
        Assert.Equal(1, loaderService.InstallCalls);
        Assert.Empty(loaderService.ConfirmedExistingFiles[0]);

        loaderService.BlockUntilCancelled = true;
        loaderService.InstallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementTask = viewModel.ConfirmLoaderInstallCommand.ExecuteAsync(null);
        await loaderService.InstallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(existingFile, Assert.Single(loaderService.ConfirmedExistingFiles[1]));
        Assert.True(viewModel.IsLoaderInstallationInProgress);

        viewModel.CancelLoaderInstallCommand.Execute(null);
        await replacementTask;

        Assert.False(viewModel.IsLoaderInstallationInProgress);
        Assert.Equal("Operacja anulowana", viewModel.LoaderConfirmationTitle);
        Assert.True(viewModel.IsLoaderConfirmationOpen);
    }

    [Fact]
    public void QuickNavigation_RestoresDropdownStateOneStepAtATime()
    {
        var viewModel = CreateViewModel();

        viewModel.OpenAddGameModalCommand.Execute(null);
        viewModel.TogglePlatformDropdownCommand.Execute(null);
        viewModel.SelectPlatformCommand.Execute("GOG");

        viewModel.GoBackCommand.Execute(null);
        Assert.True(viewModel.IsPlatformDropdownOpen);
        Assert.Equal("Nieznana", viewModel.GamePlatform);

        viewModel.GoBackCommand.Execute(null);
        Assert.False(viewModel.IsPlatformDropdownOpen);
        Assert.True(viewModel.IsAddGameModalOpen);

        viewModel.GoBackCommand.Execute(null);
        Assert.False(viewModel.IsAnyModalOpen);
        Assert.Equal(RelayPage.GameLibrary, viewModel.CurrentPage);

        viewModel.GoForwardCommand.Execute(null);
        Assert.True(viewModel.IsAddGameModalOpen);
        Assert.False(viewModel.IsPlatformDropdownOpen);
    }

    [Fact]
    public void QuickNavigation_PreservesFormFieldsAndTruncatesForwardBranch()
    {
        var viewModel = CreateViewModel();
        viewModel.OpenAddGameModalCommand.Execute(null);
        viewModel.GameName = "Test game";
        viewModel.GameInstallPath = @"D:\Games\Test";

        viewModel.GoBackCommand.Execute(null);
        Assert.False(viewModel.IsAnyModalOpen);
        viewModel.GoForwardCommand.Execute(null);
        Assert.True(viewModel.IsAddGameModalOpen);
        Assert.Equal("Test game", viewModel.GameName);
        Assert.Equal(@"D:\Games\Test", viewModel.GameInstallPath);

        viewModel.GoBackCommand.Execute(null);
        viewModel.NavigateToSettingsCommand.Execute(null);
        Assert.False(viewModel.CanGoForward);
        Assert.Equal(RelayPage.Settings, viewModel.CurrentPage);
    }

    [Fact]
    public void SettingsCategory_IsOneHistoryStep()
    {
        var viewModel = CreateViewModel();
        viewModel.NavigateToSettingsCommand.Execute(null);
        viewModel.SelectSettingsCategoryCommand.Execute("Animacje");
        viewModel.SelectSettingsCategoryCommand.Execute("Język");

        viewModel.GoBackCommand.Execute(null);
        Assert.Equal("Animacje", viewModel.SelectedSettingsCategory);

        viewModel.GoBackCommand.Execute(null);
        Assert.Equal("Wygląd", viewModel.SelectedSettingsCategory);
        Assert.True(viewModel.IsSettingsVisible);
    }

    [Fact]
    public void NaviHover_ExpandsMenuAndSoftlyBlursThePage()
    {
        var viewModel = CreateViewModel();

        viewModel.SetNaviExpanded(true);

        Assert.Equal(92, viewModel.NaviPanelHeight);
        Assert.Equal(6.5, viewModel.NaviBackdropBlurRadius);
        Assert.Equal(1, viewModel.NaviOverlayOpacity);

        viewModel.SetNaviExpanded(false);

        Assert.Equal(32, viewModel.NaviPanelHeight);
        Assert.Equal(0, viewModel.NaviBackdropBlurRadius);
        Assert.Equal(0, viewModel.NaviOverlayOpacity);
    }

    [Fact]
    public async Task UnrealModLibrary_OpensAsVisibleDedicatedPage()
    {
        var viewModel = CreateViewModel();
        var game = new GameCardViewModel(new Game
        {
            Name = "UE Fixture",
            InstallPath = Path.GetTempPath(),
            EngineName = "Unreal Engine 5",
            EngineScore = 60,
            EngineStatus = "UE"
        });

        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);

        Assert.True(viewModel.IsModLibraryVisible);
        Assert.False(viewModel.IsLibraryVisible);
        Assert.Same(game, viewModel.SelectedGame);

        viewModel.CloseModLibraryCommand.Execute(null);
        Assert.True(viewModel.IsLibraryVisible);
        Assert.False(viewModel.IsModLibraryVisible);
    }

    [Fact]
    public void ActiveMod_IsGreenOnlyWhenGameProcessIsRunning()
    {
        var mod = new ModCardViewModel(new Mod
        {
            GameId = Guid.NewGuid(),
            Name = "Fixture",
            Status = "AKTYWNY"
        });

        mod.IsGameRunning = false;
        Assert.False(mod.IsActiveAndRunning);
        Assert.True(mod.IsStatusActive);
        var changes = new List<string?>();
        mod.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        mod.IsGameRunning = true;
        Assert.True(mod.IsActiveAndRunning);
        Assert.False(mod.IsStatusActive);
        Assert.True(mod.IsStatusRunning);
        Assert.Contains(nameof(mod.IsStatusActive), changes);
        Assert.Contains(nameof(mod.IsStatusRunning), changes);

        mod.Status = "NIEZAINSTALOWANY";
        Assert.False(mod.IsActiveAndRunning);
    }

    [Fact]
    public void ModLibraryEntry_FollowsEngineDetectionState()
    {
        var unreal = new GameCardViewModel(new Game
        {
            Name = "UE Game",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "UE",
            EngineName = "Unreal Engine 5"
        });
        var unknown = new GameCardViewModel(new Game
        {
            Name = "Unknown Game",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "NK",
            EngineName = "Nieznany"
        });

        Assert.True(unreal.IsUnrealEngine);
        Assert.False(unknown.IsUnrealEngine);
        Assert.True(unreal.IsUnrealEngine != unknown.IsUnrealEngine);
    }

    [Fact]
    public void ModStatusLabel_TracksStateAndErrorDetails()
    {
        var mod = new ModCardViewModel(new Mod { GameId = Guid.NewGuid(), Name = "Fixture", Status = "AKTYWNY" });
        var changes = new List<string?>();
        mod.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.Equal("WSZYSTKO GRA", mod.StatusLabel);
        mod.IsGameRunning = true;
        Assert.Equal("WSZYSTKO GRA", mod.StatusLabel);
        mod.Status = "NIEZAINSTALOWANY";
        Assert.Equal("NIEZAINSTALOWANY", mod.StatusLabel);
        mod.Status = "WYŁĄCZONY";
        Assert.Equal("WYŁĄCZONY", mod.StatusLabel);
        mod.Status = "BŁĄD";
        Assert.Equal("BŁĄD", mod.StatusLabel);
        changes.Clear();
        mod.ErrorMessage = "Brak pliku";
        Assert.Equal("BŁĄD: Brak pliku", mod.StatusLabel);
        Assert.Contains(nameof(mod.StatusLabel), changes);
    }

    [Fact]
    public void ModOptions_DeleteAndRestartOpenConfirmationModal()
    {
        var viewModel = CreateViewModel();
        var mod = new ModCardViewModel(new Mod
        {
            GameId = Guid.NewGuid(),
            Name = "Infinite Oxygen",
            ArchiveSize = 2048,
            Format = "ZIP",
            ModType = "IoStore Mod",
            Status = "NIEZAINSTALOWANY"
        });

        viewModel.ToggleModOptionsCommand.Execute(mod);
        Assert.True(mod.IsOptionsOpen);
        Assert.Same(mod, viewModel.SelectedModCard);

        viewModel.OpenRestartModConfirmationCommand.Execute(mod);
        Assert.True(viewModel.IsRestartModConfirmation);
        Assert.True(viewModel.IsDeleteModConfirmationOpen);

        viewModel.CloseModalCommand.Execute(null);
        viewModel.OpenDeleteModConfirmationCommand.Execute(mod);
        Assert.False(viewModel.IsRestartModConfirmation);
        Assert.True(viewModel.IsDeleteModConfirmationOpen);
    }

    [Fact]
    public async Task DeleteSelectedMod_RetainsWarningModWhenDeploymentCannotBeSafelyRemoved()
    {
        var game = new Game { Name = "Fixture Game", InstallPath = Path.GetTempPath() };
        var mod = new Mod
        {
            GameId = game.Id,
            Name = "Fixture mod",
            Status = "OSTRZEŻENIE"
        };
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var repository = new StubModRepository();
        repository.Mods.Add(mod);
        var library = new StubModLibraryService
        {
            DisableResult = new ModImportResult
            {
                Name = mod.Name,
                ArchivePath = "",
                ArchiveSize = 0,
                Format = "ZIP",
                ModType = mod.ModType,
                Status = "OSTRZEŻENIE",
                CopiedFiles = [],
                BackupFiles = [],
                ErrorMessage = "Nie można potwierdzić pochodzenia pliku."
            }
        };
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modLibraryService: library);
        viewModel.SelectedGame = new GameCardViewModel(game);
        viewModel.SelectedModCard = new ModCardViewModel(mod);

        await viewModel.DeleteSelectedModCommand.ExecuteAsync(null);

        Assert.Equal(1, library.DisableCount);
        var retained = Assert.Single(repository.Mods);
        Assert.Equal(mod.Id, retained.Id);
        Assert.Equal("OSTRZEŻENIE", retained.Status);
        Assert.Equal("Nie można potwierdzić pochodzenia pliku.", retained.ErrorMessage);
    }

    [Fact]
    public async Task DisableMod_ShowsAllActiveTransitiveDependentsAndCancelLeavesDeploymentsAlone()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var target = new Mod { GameId = game.Id, Name = "Shared library", Status = "AKTYWNY" };
        var direct = new Mod { GameId = game.Id, Name = "Direct mod", Status = "AKTYWNY" };
        var indirect = new Mod { GameId = game.Id, Name = "Indirect mod", Status = "AKTYWNY" };
        var repository = new StubModRepository();
        repository.Mods.AddRange([target, direct, indirect]);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var graph = new StubModDependencyGraphService();
        graph.Dependents[target.Id] = new ModDependencyGraphTraversal
        {
            Nodes =
            [
                DependentNode(direct, 1),
                DependentNode(indirect, 2),
                DependentNode(target, 3)
            ]
        };
        var library = new StubModLibraryService
        {
            DisableResult = ImportResult(target, "WYŁĄCZONY")
        };
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modLibraryService: library,
            modDependencyGraphService: graph);
        viewModel.SelectedGame = new GameCardViewModel(game);

        await viewModel.DisableModCommand.ExecuteAsync(new ModCardViewModel(target));

        Assert.True(viewModel.IsDeleteModConfirmationOpen);
        Assert.True(viewModel.IsDisableModConfirmationOpen);
        Assert.Contains("Direct mod", viewModel.DependentModsText);
        Assert.Contains("Indirect mod", viewModel.DependentModsText);
        Assert.Empty(library.DisabledModIds);
        Assert.Contains(viewModel.Notifications, item =>
            item.Title == "Wykryto próbę wyłączenia wymaganej zależności");

        viewModel.CloseModalCommand.Execute(null);

        Assert.Empty(library.DisabledModIds);
        Assert.All(repository.Mods, mod => Assert.Equal("AKTYWNY", mod.Status));
    }

    [Fact]
    public async Task DisableMod_DisablesConfirmedDependentsInReverseDependencyOrder()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var target = new Mod { GameId = game.Id, Name = "Shared library", Status = "AKTYWNY" };
        var direct = new Mod { GameId = game.Id, Name = "Direct mod", Status = "AKTYWNY" };
        var indirect = new Mod { GameId = game.Id, Name = "Indirect mod", Status = "AKTYWNY" };
        var repository = new StubModRepository();
        repository.Mods.AddRange([target, direct, indirect]);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var graph = new StubModDependencyGraphService();
        graph.Dependents[target.Id] = new ModDependencyGraphTraversal
        {
            Nodes =
            [
                DependentNode(direct, 1),
                DependentNode(indirect, 2)
            ]
        };
        var library = new StubModLibraryService
        {
            DisableResult = ImportResult(target, "WYŁĄCZONY")
        };
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modLibraryService: library,
            modDependencyGraphService: graph);
        viewModel.SelectedGame = new GameCardViewModel(game);
        var targetCard = new ModCardViewModel(target);

        await viewModel.DisableModCommand.ExecuteAsync(targetCard);
        await viewModel.ConfirmSelectedModActionCommand.ExecuteAsync(null);

        Assert.Equal([indirect.Id, direct.Id, target.Id], library.DisabledModIds);
        Assert.False(graph.LastIncludeOptional);
        Assert.All(repository.Mods, mod => Assert.Equal("WYŁĄCZONY", mod.Status));
        Assert.Contains(viewModel.Notifications, item => item.Title == "Wyłączono powiązane mody");
    }

    [Fact]
    public async Task DeleteSelectedMod_DisablesDependentsButDeletesOnlySelectedMod()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var target = new Mod { GameId = game.Id, Name = "Shared library", Status = "AKTYWNY" };
        var dependent = new Mod { GameId = game.Id, Name = "Dependent mod", Status = "AKTYWNY" };
        var repository = new StubModRepository();
        repository.Mods.AddRange([target, dependent]);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var graph = new StubModDependencyGraphService();
        graph.Dependents[target.Id] = new ModDependencyGraphTraversal
        {
            Nodes = [DependentNode(dependent, 1)]
        };
        var warehouse = new StubModWarehouseService();
        var library = new StubModLibraryService
        {
            DisableResult = ImportResult(target, "WYŁĄCZONY")
        };
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modLibraryService: library,
            modWarehouse: warehouse,
            modDependencyGraphService: graph);
        viewModel.SelectedGame = new GameCardViewModel(game);
        viewModel.SelectedModCard = new ModCardViewModel(target);

        await viewModel.DeleteSelectedModCommand.ExecuteAsync(null);

        Assert.Contains("Dependent mod", viewModel.DependentModsText);
        Assert.Empty(library.DisabledModIds);

        await viewModel.ConfirmSelectedModActionCommand.ExecuteAsync(null);

        Assert.Equal([dependent.Id, target.Id], library.DisabledModIds);
        var remaining = Assert.Single(repository.Mods);
        Assert.Equal(dependent.Id, remaining.Id);
        Assert.Equal("WYŁĄCZONY", remaining.Status);
        Assert.Equal(target.Id, Assert.Single(warehouse.StagedModIds));
        Assert.Equal(1, warehouse.CommitCount);
        Assert.Contains(viewModel.Notifications, item => item.Title == "Usunięto mod i wyłączono zależne");
    }

    [Fact]
    public async Task DeleteSelectedMod_RollsBackArchiveRecordAndDeploymentsWhenCommitFails()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var target = new Mod { GameId = game.Id, Name = "Shared library", Status = "AKTYWNY" };
        var dependent = new Mod { GameId = game.Id, Name = "Dependent mod", Status = "AKTYWNY" };
        var repository = new StubModRepository();
        repository.Mods.AddRange([target, dependent]);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var graph = new StubModDependencyGraphService();
        graph.Dependents[target.Id] = new ModDependencyGraphTraversal
        {
            Nodes = [DependentNode(dependent, 1)]
        };
        var warehouse = new StubModWarehouseService { ThrowOnCommit = true };
        var library = new StubModLibraryService
        {
            DisableResult = ImportResult(target, "WYŁĄCZONY"),
            InstallResultFactory = mod => ImportResult(mod, "AKTYWNY")
        };
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modLibraryService: library,
            modWarehouse: warehouse,
            modDependencyGraphService: graph);
        viewModel.SelectedGame = new GameCardViewModel(game);
        viewModel.SelectedModCard = new ModCardViewModel(target);

        await viewModel.DeleteSelectedModCommand.ExecuteAsync(null);
        await viewModel.ConfirmSelectedModActionCommand.ExecuteAsync(null);

        Assert.Equal(1, warehouse.RestoreCount);
        Assert.Equal(2, repository.Mods.Count);
        Assert.All(repository.Mods, mod => Assert.Equal("AKTYWNY", mod.Status));
        Assert.Equal([target.Id, dependent.Id], library.InstalledModIds);
        Assert.Contains(viewModel.Notifications, item => item.Title == "Cofnięto operację z powodu błędu");
    }

    [Fact]
    public async Task DisableMod_RestoresAlreadyDisabledModsWhenLaterDisableFails()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var target = new Mod { GameId = game.Id, Name = "Shared library", Status = "AKTYWNY" };
        var dependent = new Mod { GameId = game.Id, Name = "Dependent mod", Status = "AKTYWNY" };
        var repository = new StubModRepository();
        repository.Mods.AddRange([target, dependent]);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var graph = new StubModDependencyGraphService();
        graph.Dependents[target.Id] = new ModDependencyGraphTraversal
        {
            Nodes = [DependentNode(dependent, 1)]
        };
        var library = new StubModLibraryService
        {
            DisableResultFactory = mod => ImportResult(
                mod,
                mod.Id == target.Id ? "OSTRZEŻENIE" : "WYŁĄCZONY"),
            InstallResultFactory = mod => ImportResult(mod, "AKTYWNY")
        };
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modLibraryService: library,
            modDependencyGraphService: graph);
        viewModel.SelectedGame = new GameCardViewModel(game);

        await viewModel.DisableModCommand.ExecuteAsync(new ModCardViewModel(target));
        await viewModel.ConfirmSelectedModActionCommand.ExecuteAsync(null);

        Assert.Equal([dependent.Id, target.Id], library.DisabledModIds);
        Assert.Equal([target.Id, dependent.Id], library.InstalledModIds);
        Assert.All(repository.Mods, mod => Assert.Equal("AKTYWNY", mod.Status));
        Assert.Contains(viewModel.Notifications, item =>
            item.Title == "Cofnięto operację z powodu błędu"
            && item.Message.Contains("Poprzedni stan wdrożeń został przywrócony.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallMod_BlocksOnlyConfirmedUnsatisfiedRequiredDependencies()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var mod = new Mod { GameId = game.Id, Name = "Candidate mod" };
        var repository = new StubModRepository();
        repository.Mods.Add(mod);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var check = new StubModDependencyCheckService
        {
            Results =
            [
                DependencyRecord(game.Id, mod.Id, ModDependencyCheckStatus.Disabled)
            ]
        };
        var library = new StubModLibraryService();
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modLibraryService: library,
            modDependencyCheckService: check);
        viewModel.SelectedGame = new GameCardViewModel(game);

        await viewModel.InstallModCommand.ExecuteAsync(new ModCardViewModel(mod));

        Assert.Equal(0, library.InstallCount);
        var notification = Assert.Single(viewModel.Notifications);
        Assert.Equal("Zablokowano aktywację moda", notification.Title);
        Assert.Contains("Fixture dependency is missing", notification.Message);
    }

    [Fact]
    public async Task InstallMod_AllowsOptionalMissingDependencyAndWarnsForAmbiguousRequirement()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var mod = new Mod { GameId = game.Id, Name = "Candidate mod" };
        var repository = new StubModRepository();
        repository.Mods.Add(mod);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var optional = DependencyRecord(game.Id, mod.Id, ModDependencyCheckStatus.OptionalMissing);
        var ambiguous = DependencyRecord(game.Id, mod.Id, ModDependencyCheckStatus.Ambiguous);
        var check = new StubModDependencyCheckService
        {
            Results =
            [
                optional with
                {
                    Results =
                    [
                        optional.Results[0] with { Kind = ModDependencyKind.Optional },
                        ambiguous.Results[0]
                    ]
                }
            ]
        };
        var library = new StubModLibraryService
        {
            InstallResult = ImportResult(mod, "AKTYWNY")
        };
        var viewModel = CreateViewModel(
            completion: TimeSpan.Zero,
            idle: TimeSpan.Zero,
            repository: games,
            modRepository: repository,
            modLibraryService: library,
            modDependencyCheckService: check);
        viewModel.SelectedGame = new GameCardViewModel(game);

        await viewModel.InstallModCommand.ExecuteAsync(new ModCardViewModel(mod));

        Assert.Equal(1, library.InstallCount);
        Assert.Contains(viewModel.Notifications, item => item.Title == "Niepewne wymagania moda");
        Assert.DoesNotContain(viewModel.Notifications, item => item.Title == "Zablokowano aktywację moda");
    }

    [Fact]
    public async Task InstallMod_AllowsUnanalyzedModWithoutDependencyProblem()
    {
        var game = new Game { Name = "Unanalyzed Dependency Game", InstallPath = Path.GetTempPath() };
        var mod = new Mod { GameId = game.Id, Name = "Subnautica 2 fixture" };
        var repository = new StubModRepository();
        repository.Mods.Add(mod);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var unanalyzed = DependencyRecord(game.Id, mod.Id, ModDependencyCheckStatus.Unknown);
        unanalyzed = unanalyzed with
        {
            Results =
            [
                unanalyzed.Results[0] with
                {
                    Kind = ModDependencyKind.Analysis,
                    AnalysisStatus = ModDependencyAnalysisStatus.NotAnalyzed,
                    IsProblem = true,
                    Reason = "Analiza nie została wykonana."
                }
            ]
        };
        var check = new StubModDependencyCheckService { Results = [unanalyzed] };
        var library = new StubModLibraryService
        {
            InstallResult = ImportResult(mod, "AKTYWNY")
        };
        var viewModel = CreateViewModel(
            completion: TimeSpan.Zero,
            idle: TimeSpan.Zero,
            repository: games,
            modRepository: repository,
            modLibraryService: library,
            modDependencyCheckService: check);
        viewModel.SelectedGame = new GameCardViewModel(game);

        await viewModel.InstallModCommand.ExecuteAsync(new ModCardViewModel(mod));

        Assert.Equal(1, library.InstallCount);
        Assert.DoesNotContain(viewModel.Notifications, item =>
            item.Title.Contains("zależności", StringComparison.OrdinalIgnoreCase)
            || item.Title.Contains("Nieznany", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeploymentRecovery_RequiresConfirmationAndClearsNotificationOnlyOnSuccess()
    {
        var game = new Game { Name = "Fixture Game", InstallPath = Path.GetTempPath() };
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var mods = new StubModRepository();
        var library = new StubModLibraryService
        {
            RecoveryResult = new ModDeploymentRecoveryResult
            {
                Completed = true,
                Description = "Restored."
            }
        };
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: mods,
            modLibraryService: library);
        var notification = new RelayNotification(
            "Problem wykryty podczas weryfikacji",
            "Orphan deployment",
            DateTimeOffset.UtcNow)
        {
            VerificationGameId = game.Id,
            VerificationModId = Guid.NewGuid(),
            VerificationCode = "OrphanDeploymentRegistryEntry",
            VerificationPath = Path.Combine(game.InstallPath, "mod.zip")
        };
        viewModel.Notifications.Add(notification);
        viewModel.SelectedNotification = notification;
        viewModel.SetNotificationsOpen(true);

        Assert.True(notification.CanRecoverDeployment);
        viewModel.OpenDeploymentRecoveryConfirmationCommand.Execute(null);
        Assert.True(viewModel.IsDeploymentRecoveryConfirmationOpen);
        Assert.False(viewModel.IsNotificationsOpen);
        viewModel.SetNotificationsOpen(false);
        Assert.True(viewModel.IsDeploymentRecoveryConfirmationOpen);
        Assert.Same(notification, viewModel.SelectedNotification);

        await viewModel.ConfirmDeploymentRecoveryCommand.ExecuteAsync(null);

        Assert.Equal(1, library.RecoveryCount);
        Assert.Empty(viewModel.Notifications);
        Assert.Null(viewModel.SelectedNotification);
        Assert.False(viewModel.IsDeploymentRecoveryConfirmationOpen);
    }

    [Fact]
    public async Task RestartConfirmation_IsNotRestoredAfterCancelOrSuccessfulRestart()
    {
        var archive = Path.GetTempFileName();
        try
        {
            var game = new GameCardViewModel(new Game
            {
                Name = "Fixture", InstallPath = Path.GetTempPath(), EngineStatus = "UE"
            });
            var repository = new StubModRepository();
            var original = new Mod { GameId = game.Id, Name = "Fixture mod", ArchivePath = archive };
            await repository.UpsertAsync(original);
            var service = new StubModLibraryService();
            var viewModel = CreateViewModel(modRepository: repository, modLibraryService: service);
            viewModel.Games.Add(game);
            await viewModel.OpenModLibraryCommand.ExecuteAsync(game);
            var card = Assert.Single(viewModel.ModLibraryItems);

            viewModel.OpenRestartModConfirmationCommand.Execute(card);
            Assert.True(viewModel.IsDeleteModConfirmationOpen);
            viewModel.CloseModalCommand.Execute(null);
            viewModel.GoBackCommand.Execute(null);
            Assert.True(viewModel.IsLibraryVisible);
            Assert.False(viewModel.IsAnyModalOpen);
            viewModel.GoForwardCommand.Execute(null);
            Assert.True(viewModel.IsModLibraryVisible);
            Assert.False(viewModel.IsAnyModalOpen);

            viewModel.OpenRestartModConfirmationCommand.Execute(card);
            await viewModel.ConfirmSelectedModActionCommand.ExecuteAsync(null);
            Assert.False(viewModel.IsAnyModalOpen);
            Assert.Equal(0, service.ImportCount);
            Assert.Equal(original.Id, Assert.Single(repository.Mods).Id);
            Assert.Equal("NIEZAINSTALOWANY", Assert.Single(repository.Mods).Status);

            viewModel.GoBackCommand.Execute(null);
            Assert.True(viewModel.IsLibraryVisible);
            Assert.False(viewModel.IsAnyModalOpen);
            viewModel.GoForwardCommand.Execute(null);
            Assert.True(viewModel.IsModLibraryVisible);
            Assert.False(viewModel.IsAnyModalOpen);
            Assert.Equal(0, service.ImportCount);
            Assert.Single(repository.Mods);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public async Task QuickNavigation_DoesNotRestoreOpenRestartConfirmation()
    {
        var viewModel = CreateViewModel();
        var game = new GameCardViewModel(new Game
        {
            Name = "Fixture", InstallPath = Path.GetTempPath(), EngineStatus = "UE"
        });
        viewModel.Games.Add(game);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);
        var card = new ModCardViewModel(new Mod { GameId = game.Id, Name = "Fixture mod" });
        viewModel.OpenRestartModConfirmationCommand.Execute(card);
        viewModel.GameVersion = "1.0";
        viewModel.GoBackCommand.Execute(null);
        Assert.True(viewModel.IsLibraryVisible);
        Assert.False(viewModel.IsAnyModalOpen);
        viewModel.GoForwardCommand.Execute(null);
        Assert.True(viewModel.IsModLibraryVisible);
        Assert.False(viewModel.IsAnyModalOpen);
        Assert.Equal("1.0", viewModel.GameVersion);
    }

    [Fact]
    public void ModOptions_DismissalRestoresCardsAndIgnoresStalePopupClosures()
    {
        var viewModel = CreateViewModel();
        var gameId = Guid.NewGuid();
        var first = new ModCardViewModel(new Mod { GameId = gameId, Name = "First" });
        var second = new ModCardViewModel(new Mod { GameId = gameId, Name = "Second" });
        viewModel.ModLibraryItems.Add(first);
        viewModel.ModLibraryItems.Add(second);
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        viewModel.ToggleModOptionsCommand.Execute(first);
        Assert.True(first.IsFocused);
        Assert.Equal(5, second.FocusBlurRadius);
        Assert.Equal(0.38, second.FocusOpacity);
        Assert.Equal(10, viewModel.LibraryMenuBlurRadius);
        Assert.Equal(0.58, viewModel.LibraryMenuOpacity);
        Assert.Equal(10, viewModel.AmbientBlurRadius);
        Assert.Contains(nameof(viewModel.LibraryMenuBlurRadius), changes);
        Assert.Contains(nameof(viewModel.LibraryMenuOpacity), changes);
        Assert.Contains(nameof(viewModel.AmbientBlurRadius), changes);

        viewModel.ToggleModOptionsCommand.Execute(second);
        viewModel.CloseModOptions(first);
        Assert.True(second.IsOptionsOpen);
        Assert.Same(second, viewModel.SelectedModCard);

        viewModel.CloseModOptions(second);
        Assert.False(second.IsOptionsOpen);
        Assert.False(second.IsFocused);
        Assert.Null(viewModel.SelectedModCard);
        Assert.Equal(0, first.FocusBlurRadius);
        Assert.Equal(1, first.FocusOpacity);
        Assert.Equal(0, viewModel.LibraryMenuBlurRadius);
        Assert.Equal(1, viewModel.LibraryMenuOpacity);
        Assert.Equal(0, viewModel.AmbientBlurRadius);

        viewModel.ToggleModOptionsCommand.Execute(first);
        viewModel.OpenDeleteModConfirmationCommand.Execute(first);
        viewModel.CloseModOptions(first);
        Assert.True(viewModel.IsDeleteModConfirmationOpen);
        Assert.Same(first, viewModel.SelectedModCard);
        Assert.False(viewModel.IsModOptionsOpen);
        Assert.Equal(0, second.FocusBlurRadius);
        Assert.Equal(10, viewModel.AmbientBlurRadius);
    }

    [Fact]
    public void ModOptions_LeavingLibraryClearsFocusAndBackgroundBlur()
    {
        var viewModel = CreateViewModel();
        var mod = new ModCardViewModel(new Mod { GameId = Guid.NewGuid(), Name = "Fixture" });
        viewModel.ModLibraryItems.Add(mod);
        viewModel.CurrentPage = RelayPage.ModLibrary;
        viewModel.ToggleModOptionsCommand.Execute(mod);

        viewModel.NavigateToSettingsCommand.Execute(null);

        Assert.False(mod.IsOptionsOpen);
        Assert.False(mod.IsFocused);
        Assert.False(viewModel.IsModOptionsOpen);
        Assert.Equal(0, viewModel.AmbientBlurRadius);
        Assert.Null(viewModel.SelectedModCard);
    }

    [Fact]
    public void GameOptions_MenuOpensAsItsOwnHistoryStepAndFocusesOnlySelectedCard()
    {
        var viewModel = CreateViewModel();
        var first = new GameCardViewModel(new Game
        {
            Name = "First",
            InstallPath = Path.GetTempPath()
        });
        var second = new GameCardViewModel(new Game
        {
            Name = "Second",
            InstallPath = Path.GetTempPath()
        });
        viewModel.Games.Add(first);
        viewModel.Games.Add(second);

        viewModel.ToggleGameOptionsCommand.Execute(first);

        Assert.True(first.IsOptionsOpen);
        Assert.True(first.IsFocusCard);
        Assert.Equal(0, first.FocusBlurRadius);
        Assert.False(second.IsFocusCard);
        Assert.Equal(5, second.FocusBlurRadius);

        viewModel.GoBackCommand.Execute(null);

        Assert.False(first.IsOptionsOpen);
        Assert.Equal(0, second.FocusBlurRadius);
    }

    [Fact]
    public void EditingGame_FromOptionsClosesMenuBeforeOpeningEditor()
    {
        var viewModel = CreateViewModel();
        var card = new GameCardViewModel(new Game { Name = "Example", InstallPath = Path.GetTempPath() });
        viewModel.Games.Add(card);
        viewModel.ToggleGameOptionsCommand.Execute(card);

        viewModel.OpenEditGameModalCommand.Execute(card);

        Assert.False(viewModel.IsGameOptionsOpen);
        Assert.False(card.IsOptionsOpen);
        Assert.True(viewModel.IsEditGameModalOpen);
        Assert.Equal("Example", viewModel.GameName);
    }

    [Fact]
    public void AmbientBlur_FollowsMenuEditorNaviAndHistory()
    {
        var viewModel = CreateViewModel();
        var card = new GameCardViewModel(new Game { Name = "Example", InstallPath = Path.GetTempPath() });
        viewModel.Games.Add(card);
        var changes = 0;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(viewModel.AmbientBlurRadius))
            {
                changes++;
            }
        };

        Assert.Equal(0, viewModel.AmbientBlurRadius);
        viewModel.ToggleGameOptionsCommand.Execute(card);
        Assert.Equal(viewModel.LibraryMenuBlurRadius, viewModel.AmbientBlurRadius);
        viewModel.SetNaviExpanded(true);
        Assert.Equal(viewModel.LibraryMenuBlurRadius, viewModel.AmbientBlurRadius);
        viewModel.OpenEditGameModalCommand.Execute(card);
        Assert.Equal(viewModel.BackdropBlurRadius, viewModel.AmbientBlurRadius);
        viewModel.SetNaviExpanded(false);
        Assert.Equal(viewModel.BackdropBlurRadius, viewModel.AmbientBlurRadius);
        viewModel.GoBackCommand.Execute(null);
        Assert.Equal(viewModel.LibraryMenuBlurRadius, viewModel.AmbientBlurRadius);
        viewModel.GoBackCommand.Execute(null);
        Assert.Equal(0, viewModel.AmbientBlurRadius);
        Assert.True(changes >= 6);
    }

    [Fact]
    public async Task DeletingGame_DoesNotRestoreInvalidConfirmationFromQuickHistory()
    {
        var repository = new StubGameRepository();
        var game = new Game
        {
            Name = "Removed",
            InstallPath = Path.GetTempPath()
        };
        await repository.UpsertAsync(game);
        var viewModel = CreateViewModel(repository: repository);
        var card = new GameCardViewModel(game);
        viewModel.Games.Add(card);

        viewModel.ToggleGameOptionsCommand.Execute(card);
        viewModel.OpenDeleteConfirmationCommand.Execute(card);
        viewModel.DeleteSelectedGameCommand.Execute(null);
        await WaitUntilAsync(() => viewModel.Games.Count == 0, TimeSpan.FromSeconds(2));

        viewModel.GoBackCommand.Execute(null);

        Assert.False(viewModel.IsDeleteConfirmationOpen);
        Assert.Null(viewModel.SelectedGame);
    }

    [Fact]
    public void EngineHover_RespectsHaloPreference()
    {
        var viewModel = CreateViewModel();
        Assert.Equal(Color.Parse("#B3B6BA"), Assert.IsType<SolidColorBrush>(viewModel.EngineBrush).Color);
        viewModel.SetEngineHovered(true);
        Assert.True(viewModel.EngineHaloFillOpacity > 0);

        viewModel.DynamicHaloEnabled = false;
        Assert.Equal(0, viewModel.EngineHaloFillOpacity);
        Assert.Equal(60, viewModel.EngineWidgetSize);

        viewModel.DynamicHaloEnabled = true;
        viewModel.SetEngineHovered(false);
        Assert.Equal(0, viewModel.EngineHaloFillOpacity);
    }

    [Theory]
    [InlineData(25, 1, 0, false)]
    [InlineData(50, 0, 1, false)]
    [InlineData(75, -1, 0, true)]
    public void EngineHaloClip_FollowsClockwiseProgress(double progress, double x, double y, bool largeArc)
    {
        var halo = new ProgressHaloClip { IsWorking = true, Value = progress };
        halo.Measure(new Size(200, 200));
        halo.Arrange(new Rect(0, 0, 200, 200));

        var geometry = Assert.IsType<PathGeometry>(halo.Clip);
        var figure = Assert.Single(geometry.Figures!);
        var start = Assert.IsType<LineSegment>(figure.Segments![0]);
        var arc = Assert.IsType<ArcSegment>(figure.Segments[1]);
        var radius = arc.Size.Width;
        Assert.Equal(100, start.Point.X, 6);
        Assert.Equal(100 - radius, start.Point.Y, 6);
        Assert.Equal(100 + x * radius, arc.Point.X, 6);
        Assert.Equal(100 + y * radius, arc.Point.Y, 6);
        Assert.Equal(SweepDirection.Clockwise, arc.SweepDirection);
        Assert.Equal(largeArc, arc.IsLargeArc);
        Assert.True(figure.IsClosed);
    }

    [Fact]
    public void EngineHaloClip_HandlesZeroFullAndNonWorkingStates()
    {
        var halo = new ProgressHaloClip { IsWorking = true, Value = 0 };
        halo.Measure(new Size(200, 200));
        halo.Arrange(new Rect(0, 0, 200, 200));
        Assert.Empty(Assert.IsType<PathGeometry>(halo.Clip).Figures!);

        halo.Value = 100;
        Assert.Null(halo.Clip);
        halo.Value = 25;
        Assert.NotNull(halo.Clip);
        halo.IsWorking = false;
        Assert.Null(halo.Clip);
    }

    [Fact]
    public void EngineHover_NotifiesProgressHaloWhileWorking()
    {
        var viewModel = CreateViewModel();
        viewModel.EngineState = RelayEngineState.Working;
        var notifications = new List<string?>();
        viewModel.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

        viewModel.SetEngineHovered(true);

        Assert.Contains(nameof(viewModel.EngineHoloOpacity), notifications);
        Assert.True(viewModel.EngineHoloOpacity > 0);
    }

    [Fact]
    public async Task EngineDemo_ProgressesThroughCompletionThenReturnsToIdle()
    {
        var viewModel = CreateViewModel(
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(300),
            TimeSpan.FromMilliseconds(40));

        viewModel.SetEngineHovered(true);
        Assert.Equal(67.2, viewModel.EngineWidgetSize);
        Assert.Equal(0.9, viewModel.EngineHaloOpacity);

        var demo = viewModel.RunEngineDemoAsync();
        Assert.Equal(RelayEngineState.Working, viewModel.EngineState);
        Assert.Equal(Color.Parse("#55AEFF"), Assert.IsType<SolidColorBrush>(viewModel.EngineBrush).Color);
        Assert.True(viewModel.EngineProgress > 0);

        await WaitUntilAsync(() => viewModel.EngineState == RelayEngineState.Completed, TimeSpan.FromSeconds(2));
        Assert.Equal(100, viewModel.EngineProgress);
        Assert.Equal(Color.Parse("#55DC85"), Assert.IsType<SolidColorBrush>(viewModel.EngineBrush).Color);
        Assert.Equal(1, viewModel.EngineHaloOpacity);
        Assert.Equal(0, viewModel.CheckRevealProgress);
        Assert.True(viewModel.IsFinishFlashVisible);

        await demo;
        Assert.Equal(RelayEngineState.Idle, viewModel.EngineState);
        Assert.Equal(0, viewModel.EngineProgress);
        Assert.Equal(0, viewModel.CheckRevealProgress);
    }

    [Fact]
    public async Task AddingGame_IsPersistedAndNotUndoneByQuickNavigation()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var repository = new StubGameRepository();
            var viewModel = CreateViewModel(repository: repository);
            viewModel.OpenAddGameModalCommand.Execute(null);
            viewModel.GameName = "Example";
            viewModel.GameInstallPath = root;
            viewModel.AddGameCommand.Execute(null);

            await WaitUntilAsync(
                () => viewModel.Games.Count == 1 && !viewModel.IsBusy,
                TimeSpan.FromSeconds(5));
            Assert.Equal("Example", repository.Games.Single().Name);
            await WaitUntilAsync(() => !viewModel.IsAnyModalOpen, TimeSpan.FromSeconds(5));
            Assert.False(viewModel.IsAnyModalOpen);

            viewModel.GoBackCommand.Execute(null);
            Assert.Single(viewModel.Games);
            await WaitUntilAsync(() => viewModel.IsAddGameModalOpen, TimeSpan.FromSeconds(2));
            Assert.True(viewModel.IsAddGameModalOpen);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AddingGame_WithMissingPathShowsFailureWithoutSavingOrFakeProgress()
    {
        var viewModel = CreateViewModel();
        viewModel.OpenAddGameModalCommand.Execute(null);
        viewModel.GameName = "Missing";
        viewModel.GameInstallPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        viewModel.AddGameCommand.Execute(null);

        await WaitUntilAsync(() => viewModel.HasAddGameValidationMessage, TimeSpan.FromSeconds(2));

        Assert.Empty(viewModel.Games);
        Assert.Equal(RelayEngineState.Idle, viewModel.EngineState);
        Assert.Contains("nie znaleziono", viewModel.AddGameValidationMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InitializeAsync_ResolvesMissingBuckshotRouletteSteamAppId()
    {
        var repository = new StubGameRepository();
        var buckshot = new Game
        {
            Id = Guid.NewGuid(),
            Name = "Buckshot Roulette",
            InstallPath = Path.GetTempPath(),
            Platform = "Steam",
            SourceAppId = null
        };
        await repository.UpsertAsync(buckshot);
        var catalog = new StubGameCatalog
        {
            Games =
            [
                new CatalogGame("2835570", "Buckshot Roulette", "Steam")
            ]
        };
        var viewModel = CreateViewModel(
            repository: repository,
            gameCatalog: catalog);

        await viewModel.InitializeAsync();

        Assert.Equal("2835570", Assert.Single(repository.Games).SourceAppId);
        Assert.Equal("2835570", Assert.Single(viewModel.Games).Model.SourceAppId);
    }

    [Fact]
    public async Task InitializeAsync_LoadsGameBannersWhenWindowOpenedBeforeGamesLoaded()
    {
        var repository = new StubGameRepository();
        await repository.UpsertAsync(new Game
        {
            Name = "Stored Steam Game",
            InstallPath = Path.GetTempPath(),
            Platform = "Steam",
            SourceAppId = "730"
        });
        var icons = new StubGameIconService();
        var viewModel = CreateViewModel(repository: repository, gameIcons: icons);

        viewModel.LoadGameBanners();
        Assert.Empty(icons.BannerRequests);

        await viewModel.InitializeAsync();

        Assert.Equal("730", await icons.BannerRequested.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("730", Assert.Single(icons.BannerRequests));
    }

    [Fact]
    public async Task InitializeAsync_CreatesStableBackupFolderForStoredGames()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var installPath = Path.Combine(root, "Stored Game");
            Directory.CreateDirectory(installPath);
            var game = new Game { Name = "Stored Game", InstallPath = installPath };
            var repository = new StubGameRepository();
            await repository.UpsertAsync(game);
            var paths = new Relay.Infrastructure.Storage.AppDataPaths(Path.Combine(root, "data"));
            var viewModel = CreateViewModel(
                repository: repository,
                gameBackups: new Relay.Infrastructure.Storage.GameBackupService(paths));

            await viewModel.InitializeAsync();
            await new Relay.Infrastructure.Storage.GameBackupService(paths)
                .EnsureGameFolderAsync(game);

            Assert.Equal(
                Path.Combine(paths.BackupsDirectory, "Stored Game"),
                Assert.Single(Directory.EnumerateDirectories(paths.BackupsDirectory)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CatalogSelection_IsSavedWithoutAnExecutable()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var repository = new StubGameRepository();
            var paths = new Relay.Infrastructure.Storage.AppDataPaths(Path.Combine(root, "data"));
            var viewModel = CreateViewModel(
                repository: repository,
                gameBackups: new Relay.Infrastructure.Storage.GameBackupService(paths));
            viewModel.OpenAddGameModalCommand.Execute(null);
            await viewModel.SelectCatalogGameCommand.ExecuteAsync(new CatalogGame("2073850", "THE FINALS", "Steam"));
            viewModel.GameInstallPath = root;
            await viewModel.AddGameCommand.ExecuteAsync(null);

            var saved = Assert.Single(repository.Games);
            Assert.Equal("THE FINALS", saved.Name);
            Assert.Equal("2073850", saved.SourceAppId);
            Assert.Equal("Steam", saved.Platform);
            Assert.Null(saved.ExecutablePath);
            Assert.True(Directory.Exists(Path.Combine(paths.BackupsDirectory, "THE FINALS")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CatalogSelection_UsesMatchingSteamManifestLocationWhenAvailable()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var viewModel = CreateViewModel(detectionService: new StubGameDetectionService(root));
            viewModel.OpenAddGameModalCommand.Execute(null);

            await viewModel.SelectCatalogGameCommand.ExecuteAsync(
                new CatalogGame("2073850", "THE FINALS", "Steam"));

            Assert.Equal(root, viewModel.GameInstallPath);
            Assert.True(viewModel.IsGamePathValid);
            Assert.Contains("bibliotece Steam", viewModel.GameDetectionStatus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NotificationBadge_CountsUnreadUntilDetailsAreOpened()
    {
        var viewModel = CreateViewModel();
        var first = new RelayNotification("First", "Details", DateTimeOffset.UtcNow);
        var second = new RelayNotification("Second", "Details", DateTimeOffset.UtcNow);
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        viewModel.Notifications.Add(first);
        viewModel.Notifications.Add(second);

        Assert.Equal(2, viewModel.UnreadNotificationCount);
        Assert.True(viewModel.HasUnreadNotifications);
        viewModel.SetNotificationsOpen(true);
        Assert.Equal(2, viewModel.UnreadNotificationCount);

        viewModel.SelectNotificationCommand.Execute(first);
        Assert.Equal(1, viewModel.UnreadNotificationCount);
        Assert.True(viewModel.SelectedNotification!.IsRead);
        Assert.Equal(2, viewModel.Notifications.Count);
        viewModel.SelectNotificationCommand.Execute(viewModel.SelectedNotification);
        Assert.Equal(1, viewModel.UnreadNotificationCount);

        viewModel.Notifications.Remove(second);
        Assert.Equal(0, viewModel.UnreadNotificationCount);
        Assert.False(viewModel.HasUnreadNotifications);
        Assert.True(viewModel.HasNotifications);
        Assert.Contains(nameof(viewModel.UnreadNotificationCount), changes);
        Assert.Contains(nameof(viewModel.HasUnreadNotifications), changes);
        viewModel.ClearSelectedNotificationCommand.Execute(null);
        Assert.False(viewModel.HasNotifications);
    }

    [Fact]
    public void NotificationBadge_IdenticalNotificationsAreReadIndividually()
    {
        var viewModel = CreateViewModel();
        var first = new RelayNotification("Same", "Details", DateTimeOffset.UtcNow);
        var second = first with { };
        viewModel.Notifications.Add(first);
        viewModel.Notifications.Add(second);

        viewModel.SelectNotificationCommand.Execute(second);

        Assert.False(viewModel.Notifications[0].IsRead);
        Assert.True(viewModel.Notifications[1].IsRead);
        Assert.Equal(1, viewModel.UnreadNotificationCount);
    }

    [Fact]
    public void ClosingNotifications_ClearsBlurDetailsAndRestoreConfirmation()
    {
        var viewModel = CreateViewModel();
        viewModel.SetNotificationsOpen(true);
        viewModel.SetNaviExpanded(true);
        viewModel.SelectedNotification = new RelayNotification(
            "Wykryto zagrożenie",
            "Test",
            DateTimeOffset.Now,
            CanRestore: true);
        viewModel.IsRestoreConfirmationOpen = true;

        Assert.Equal(10, viewModel.LibraryMenuBlurRadius);
        viewModel.SetNotificationsOpen(false);

        Assert.False(viewModel.IsNotificationsOpen);
        Assert.Equal(0, viewModel.LibraryMenuBlurRadius);
        Assert.Equal(6.5, viewModel.AmbientBlurRadius);
        Assert.Null(viewModel.SelectedNotification);
        Assert.False(viewModel.IsRestoreConfirmationOpen);
    }

    [Fact]
    public async Task ConfirmModImport_ClosesModalWhileImportIsPending()
    {
        var modLibrary = new StubModLibraryService
        {
            ImportGate = new TaskCompletionSource<ModImportResult>(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var modRepository = new StubModRepository();
        var viewModel = CreateViewModel(
            modLibraryService: modLibrary,
            modRepository: modRepository);
        var game = new Game
        {
            Id = Guid.NewGuid(),
            Name = "Fixture",
            InstallPath = Path.GetTempPath()
        };
        var card = new GameCardViewModel(game);

        viewModel.OpenAddModModalCommand.Execute(card);
        Assert.True(viewModel.IsAddModModalOpen);
        viewModel.QueueModArchive("C:\\RelayTests\\fixture.zip");

        var confirmTask = viewModel.ConfirmModImportCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsAddModModalOpen);
        Assert.False(viewModel.IsAnyModalOpen);
        Assert.Equal(RelayEngineState.Working, viewModel.EngineState);
        Assert.Equal("SHIELD", viewModel.EngineTitle);
        Assert.Contains("Microsoft Defender", viewModel.EngineDescription,
            StringComparison.OrdinalIgnoreCase);

        modLibrary.ImportGate.SetResult(new ModImportResult
        {
            Name = "fixture",
            ArchivePath = "C:\\RelayTests\\fixture.zip",
            ArchiveSize = 1,
            Format = "ZIP",
            ModType = "Fixture",
            Status = "NIEZAINSTALOWANY",
            CopiedFiles = [],
            BackupFiles = []
        });
        await confirmTask;
    }

    [Fact]
    public async Task OkClearsSelectedShieldNotificationAndResetsEngine()
    {
        var viewModel = CreateViewModel();
        await viewModel.ShowShieldThreatAsync(
            "SHIELD wykrył zagrożenie.",
            new RelayShieldScanResult
            {
                TargetPath = "C:\\RelayTests\\threat.zip",
                TargetName = "threat.zip",
                Status = "THREAT_FOUND",
                ExitCode = 2,
                Output = "Threat found",
                Sha256 = new string('B', 64),
                ThreatCount = 1
            },
            "Threat Mod");

        viewModel.SelectNotificationCommand.Execute(viewModel.Notifications[0]);
        viewModel.ClearSelectedNotificationCommand.Execute(null);

        Assert.Empty(viewModel.Notifications);
        Assert.False(viewModel.HasNotifications);
        Assert.Null(viewModel.SelectedNotification);
        Assert.Equal(RelayEngineState.Idle, viewModel.EngineState);
    }

    [Fact]
    public async Task ShieldThreatWithoutMetadata_PresentsSafetyAdviceWithoutInventingDefenderEvidence()
    {
        var viewModel = CreateViewModel();
        await viewModel.ShowShieldThreatAsync("SHIELD wykrył zagrożenie.");

        var notification = Assert.Single(viewModel.Notifications);
        Assert.True(notification.IsVirusNotification);
        Assert.False(notification.CanRestore);
        Assert.Contains("Nie uruchamiaj", notification.RecommendedAction);
        Assert.Contains("Nie podano", notification.UsefulInformation);
        Assert.DoesNotContain("Defender zgłosił przeniesienie", notification.UsefulInformation);
    }

    [Fact]
    public async Task ShieldThreat_PersistsRedEngineAndAddsNotification()
    {
        MainWindowViewModel.DisableAvaloniaUiDispatcher();
        var viewModel = CreateViewModel();

        await viewModel.ShowShieldThreatAsync(
            "SHIELD wykrył zagrożenie EICAR-Test-File w archiwum.",
            new RelayShieldScanResult
            {
                TargetPath = "C:\\RelayTests\\eicar.zip",
                TargetName = "eicar.zip",
                Status = "THREAT_FOUND",
                ExitCode = 2,
                Output = "Threat: EICAR-Test-File",
                Sha256 = new string('A', 64),
                Severity = "WYSOKIE",
                DefenderAction = "Zablokowano element",
                Reason = "Threat detected",
                DetectedThreats = ["EICAR-Test-File"],
                ThreatCount = 1,
                WasQuarantined = false
            },
            "EICAR Test");

        Assert.True(Assert.Single(viewModel.Notifications).IsVirusNotification);
        Assert.Equal(RelayEngineState.Error, viewModel.EngineState);
        Assert.True(viewModel.IsEngineError);
        Assert.True(viewModel.IsFinishFlashVisible);
        var brush = Assert.IsType<Avalonia.Media.SolidColorBrush>(viewModel.EngineBrush);
        Assert.Equal((byte)240, brush.Color.R);
        Assert.Equal((byte)79, brush.Color.G);
        Assert.Equal((byte)88, brush.Color.B);
        Assert.Single(viewModel.Notifications);
        Assert.Contains("zagrożenie", viewModel.Notifications[0].Title,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal("EICAR Test", viewModel.Notifications[0].ModName);
        Assert.Equal("WYSOKIE", viewModel.Notifications[0].Severity);
        Assert.Equal(1, viewModel.Notifications[0].ThreatCount);
        Assert.False(viewModel.Notifications[0].CanRestore);

        viewModel.SelectNotificationCommand.Execute(viewModel.Notifications[0]);
        Assert.True(viewModel.IsThreatDetailsVisible);
        Assert.Equal(RelayEngineState.Idle, viewModel.EngineState);
        Assert.False(viewModel.IsFinishFlashVisible);
        viewModel.OpenRestoreConfirmationCommand.Execute(null);
        Assert.False(viewModel.IsRestoreConfirmationOpen);
    }

    [Fact]
    public async Task IconPickerFailure_IsReportedWithoutChangingGame()
    {
        var picker = new StubFilePicker { ImageError = new InvalidOperationException("Picker unavailable") };
        var errors = new StubErrorHandler();
        var repository = new StubGameRepository();
        var game = new Game { Name = "Example", InstallPath = Path.GetTempPath() };
        await repository.UpsertAsync(game);
        var viewModel = CreateViewModel(repository: repository, picker: picker, errorHandler: errors);
        var card = new GameCardViewModel(game);

        viewModel.OpenEditGameModalCommand.Execute(card);
        await viewModel.ChooseGameIconCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasAddGameValidationMessage);
        Assert.Single(errors.Exceptions);
        Assert.Same(picker.ImageError, errors.Exceptions[0]);
        Assert.Null(repository.Games.Single().IconPath);
    }

    private static MainWindowViewModel CreateViewModel(
        TimeSpan? tick = null,
        TimeSpan? completion = null,
        TimeSpan? idle = null,
        StubGameRepository? repository = null,
        StubGameDetectionService? detectionService = null,
        StubFilePicker? picker = null,
        StubErrorHandler? errorHandler = null,
        IModRepository? modRepository = null,
        IModLibraryService? modLibraryService = null,
        IGameArtworkService? gameArtwork = null,
        IGameCatalog? gameCatalog = null,
        IModShieldResults? modShieldResults = null,
        IModWarehouseService? modWarehouse = null,
        IGameBackupService? gameBackups = null,
        IGameIconService? gameIcons = null,
        IModLoaderService? modLoaderService = null,
        IModDependencyCheckService? modDependencyCheckService = null,
        IDependencyNotificationService? dependencyNotifications = null,
        IModDependencyGraphService? modDependencyGraphService = null,
        IModLoadOrderService? modLoadOrderService = null)
    {
        var paths = new StubAppDataPaths();
        return new MainWindowViewModel(
            picker ?? new StubFilePicker(),
            new StubSettingsStore(),
            repository ?? new StubGameRepository(),
            gameCatalog ?? new StubGameCatalog(),
            detectionService ?? new StubGameDetectionService(),
            gameIcons ?? new StubGameIconService(),
            new StubGameFolderOpener(),
            paths,
            new StubOperationLogger(),
            errorHandler ?? new StubErrorHandler(),
            tick,
            completion,
            idle,
            modRepository: modRepository,
            modLibraryService: modLibraryService,
            modWarehouse: modWarehouse,
            gameArtwork: gameArtwork,
            modShieldResults: modShieldResults,
            gameBackups: gameBackups,
            modLoaderService: modLoaderService,
            modDependencyCheckService: modDependencyCheckService ?? new StubModDependencyCheckService(),
            dependencyNotifications: dependencyNotifications,
            modDependencyGraphService: modDependencyGraphService ?? new StubModDependencyGraphService(),
            modLoadOrderService: modLoadOrderService);
    }

    private static ModDependencyGraphReachableNode DependentNode(Mod mod, int depth) =>
        new()
        {
            Node = new ModDependencyGraphNode
            {
                Key = mod.Id.ToString("N"),
                GameId = mod.GameId,
                TargetKind = ModDependencyTargetKind.Mod,
                TargetIdentifier = mod.Id.ToString("D"),
                RelayModId = mod.Id,
                Name = mod.Name,
                IsInLibrary = true,
                IsInstalled = mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
            },
            Depth = depth
        };

    private static ModImportResult ImportResult(Mod mod, string status) =>
        new()
        {
            Name = mod.Name,
            ArchivePath = mod.ArchivePath ?? string.Empty,
            ArchiveSize = mod.ArchiveSize,
            Format = mod.Format,
            ModType = mod.ModType,
            Status = status,
            CopiedFiles = [],
            BackupFiles = []
        };

    private static ModDependencyCheckRecord DependencyRecord(
        Guid gameId,
        Guid sourceModId,
        ModDependencyCheckStatus status) =>
        new()
        {
            GameId = gameId,
            SourceModId = sourceModId,
            CheckedAt = DateTimeOffset.UtcNow,
            Results =
            [
                new ModDependencyCheckResult
                {
                    GameId = gameId,
                    RootModId = sourceModId,
                    DeclaringModId = sourceModId,
                    Status = status,
                    Kind = ModDependencyKind.Required,
                    TargetKind = ModDependencyTargetKind.Mod,
                    TargetIdentifier = "missing-target",
                    RawDeclaration = "missing-target",
                    Source = "test",
                    Confidence = ModIdentityConfidence.Confirmed,
                    AnalysisStatus = ModDependencyAnalysisStatus.Succeeded,
                    Reason = "Fixture dependency is missing.",
                    IsProblem = true
                }
            ]
        };

    private sealed class StubModDependencyCheckService : IModDependencyCheckService
    {
        public IReadOnlyList<ModDependencyCheckRecord> Results { get; set; } = [];
        public List<Mod> CheckedMods { get; } = [];

        public Task<IReadOnlyList<ModDependencyCheckRecord>> CheckAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            ModDeploymentVerificationResult deploymentState,
            IReadOnlySet<Guid>? staleIdentityModIds = null,
            CancellationToken cancellationToken = default,
            IProgress<ModDependencyCheckProgress>? progress = null)
        {
            CheckedMods.AddRange(mods);
            progress?.Report(new ModDependencyCheckProgress(mods.Count, mods.Count));
            return Task.FromResult(Results);
        }

        public Task<IReadOnlyList<ModDependencyCheckRecord>> GetResultsAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModDependencyCheckRecord>>(
                Results.Where(record => record.GameId == gameId).ToArray());

        public Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluateAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            ModDeploymentVerificationResult deploymentState,
            IReadOnlySet<Guid>? staleIdentityModIds = null,
            CancellationToken cancellationToken = default) =>
            CheckAsync(game, mods, deploymentState, staleIdentityModIds, cancellationToken);

        public Task<IReadOnlyList<ModDependencyCheckRecord>> EvaluatePlannedAsync(
            Game game,
            IReadOnlyList<Mod> persistedMods,
            IReadOnlyList<Mod> plannedMods,
            IReadOnlySet<Guid>? staleIdentityModIds = null,
            CancellationToken cancellationToken = default) =>
            CheckAsync(
                game,
                plannedMods,
                new ModDeploymentVerificationResult { Issues = [], RequiredBackupPaths = [] },
                staleIdentityModIds,
                cancellationToken);
    }

    private sealed class StubModDependencyGraphService : IModDependencyGraphService
    {
        public Dictionary<Guid, ModDependencyGraphTraversal> Dependents { get; } = [];
        public bool? LastIncludeOptional { get; private set; }

        public Task<ModDependencyGraph> GetGraphAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDependencyGraph { GameId = gameId });

        public Task<ModDependencyGraphTraversal> GetDependenciesAsync(
            Guid gameId,
            Guid modId,
            bool includeIndirect = true,
            bool includeOptional = true,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDependencyGraphTraversal());

        public Task<ModDependencyGraphTraversal> GetDependentsAsync(
            Guid gameId,
            Guid modId,
            bool includeIndirect = true,
            bool includeOptional = true,
            CancellationToken cancellationToken = default)
        {
            LastIncludeOptional = includeOptional;
            return Task.FromResult(Dependents.TryGetValue(modId, out var traversal)
                ? traversal
                : new ModDependencyGraphTraversal());
        }

        public Task<ModDependencyGraphTraversal> GetDependentsAsync(
            Guid gameId,
            ModDependencyTargetKind targetKind,
            string targetIdentifier,
            bool includeIndirect = true,
            bool includeOptional = true,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDependencyGraphTraversal());
    }

    private sealed class StubDependencyNotificationService(DependencyNotification notification)
        : IDependencyNotificationService
    {
        private DependencyNotification _notification = notification;

        public Task<IReadOnlyList<DependencyNotification>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DependencyNotification>>([_notification]);

        public Task<IReadOnlyList<DependencyNotification>> SynchronizeAsync(
            Game game, IReadOnlyList<Mod> mods, IReadOnlyList<ModDependencyCheckRecord> records,
            CancellationToken cancellationToken = default) => GetAllAsync(cancellationToken);

        public Task<IReadOnlyList<DependencyNotification>> SynchronizeLoadOrderAsync(
            Game game, IReadOnlyList<Mod> mods, CancellationToken cancellationToken = default) =>
            GetAllAsync(cancellationToken);

        public Task<bool> AcknowledgeAsync(string id, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
        {
            if (_notification.Id != id || _notification.UpdatedAt != updatedAt)
                return Task.FromResult(false);
            _notification = _notification with { IsRead = true };
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<DependencyNotification>> RefreshBackgroundAsync(CancellationToken cancellationToken = default) =>
            GetAllAsync(cancellationToken);
    }

    private sealed class StubModShieldResults(Guid first, Guid second) : IModShieldResults
    {
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ModShieldSummary> FirstResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InvalidateAsync(Mod mod, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordAsync(Mod mod, RelayShieldScanResult archive, RelayShieldScanResult? work,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ModShieldSummary> GetSummaryAsync(
            Guid gameId, IReadOnlyList<Mod> mods, CancellationToken cancellationToken = default)
        {
            if (gameId == first)
            {
                FirstStarted.TrySetResult();
                return FirstResult.Task;
            }
            return Task.FromResult(gameId == second
                ? new ModShieldSummary(2, 1, 0, 0, 1)
                : new ModShieldSummary(0, 0, 0, 0, 0));
        }
    }

    private sealed class PendingArtworkService : IGameArtworkService
    {
        private readonly TaskCompletionSource<string?> _completion = new();
        public List<(string? Id, CancellationToken Token)> Requests { get; } = [];
        public Task<string?> GetSteamHeroAsync(string? appId, CancellationToken cancellationToken = default)
        {
            Requests.Add((appId, cancellationToken));
            return _completion.Task;
        }
        public void Complete() => _completion.SetResult(null);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(TestEnvironment.RootDirectory, $"Case.{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var started = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - started > timeout)
            {
                throw new TimeoutException("The expected view-model state was not reached.");
            }

            await Task.Delay(5);
        }
    }

    private sealed class StubFilePicker : IFilePickerService
    {
        public Exception? ImageError { get; init; }

        public Task<string?> PickFolderAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> PickGameExecutableAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> PickImageAsync(CancellationToken cancellationToken = default) =>
            ImageError is null ? Task.FromResult<string?>(null) : Task.FromException<string?>(ImageError);

        public Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class StubSettingsStore : IAppSettingsStore
    {
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppSettings());

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StubModRepository : IModRepository
    {
        public List<Mod> Mods { get; } = [];

        public Task<IReadOnlyList<Mod>> GetByGameAsync(Guid gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Mod>>(Mods.Where(mod => mod.GameId == gameId).ToArray());

        public Task UpsertAsync(Mod mod, CancellationToken cancellationToken = default)
        {
            Mods.RemoveAll(item => item.Id == mod.Id);
            Mods.Add(mod);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Mods.RemoveAll(mod => mod.Id == id) != 0);
    }

    private sealed class StubModLoadOrderService : IModLoadOrderService
    {
        public ModLoadOrderRecord Result { get; set; } = null!;
        public Guid? RefreshedGameId { get; private set; }

        public Task<ModLoadOrderRecord> RefreshAsync(
            Game game,
            CancellationToken cancellationToken = default,
            IReadOnlySet<Guid>? staleIdentityModIds = null)
        {
            RefreshedGameId = game.Id;
            return Task.FromResult(Result);
        }

        public Task<ModLoadOrderRecord?> GetAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ModLoadOrderRecord?>(null);
    }

    private sealed class StubModLibraryService : IModLibraryService
    {
        public int ImportCount { get; private set; }
        public int DisableCount { get; private set; }
        public int InstallCount { get; private set; }
        public int RecoveryCount { get; private set; }
        public IOException? VerificationFailure { get; init; }
        public List<Guid> VerifiedModIds { get; } = [];
        public List<Guid> DisabledModIds { get; } = [];
        public List<Guid> InstalledModIds { get; } = [];
        public TaskCompletionSource<ModImportResult>? ImportGate { get; set; }
        public ModImportResult? DisableResult { get; set; }
        public Func<Mod, ModImportResult>? DisableResultFactory { get; set; }
        public ModImportResult? InstallResult { get; init; }
        public Func<Mod, ModImportResult>? InstallResultFactory { get; set; }
        public ModDeploymentRecoveryResult? RecoveryResult { get; init; }

        public async Task<ModImportResult> ImportAsync(
            Guid gameId, string gameName, string installPath, string archivePath,
            CancellationToken cancellationToken = default)
        {
            ImportCount++;
            if (ImportGate is not null)
                await ImportGate.Task.WaitAsync(cancellationToken);
            return new ModImportResult
            {
                Name = "Fixture mod", ArchivePath = archivePath, ArchiveSize = 1, Format = "ZIP",
                ModType = "Fixture", Status = "NIEZAINSTALOWANY", CopiedFiles = [], BackupFiles = []
            };
        }

        public string FindPakDirectory(string installPath) => installPath;
        public string FindGodotModDirectory(string installPath) =>
            Path.Combine(installPath, "mods-unpacked");
        public string FindUnityModDirectory(string installPath) =>
            Path.Combine(installPath, "Managed");
        public GodotModLoaderStatus DetectGodotModLoader(string installPath) =>
            GodotModLoaderStatus.BrakPotwierdzenia;
        public BepInExInstallation DetectBepInEx(string installPath, string? executablePath = null) =>
            new();
        public Task<ModImportResult> ImportLoaderPackageAsync(
            Guid gameId, string gameName, string installPath, string archivePath, Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModImportResult>(new NotSupportedException());
        public Task<ModVerificationResult> VerifyAsync(
            Mod mod,
            string installPath,
            CancellationToken cancellationToken = default)
        {
            if (VerificationFailure is not null)
                return Task.FromException<ModVerificationResult>(VerificationFailure);
            VerifiedModIds.Add(mod.Id);
            return Task.FromResult(new ModVerificationResult
            {
                IsHealthy = true,
                ErrorMessage = null,
                RepairedPaths = []
            });
        }
        public Task<ModIdentity> AnalyzeIdentityAsync(
            Game game,
            Mod mod,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ModIdentity>(new NotSupportedException());
        public bool IsIdentityCurrent(Mod mod) => true;
        public Task<ModDeploymentVerificationResult> VerifyDeploymentStateAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDeploymentVerificationResult
            {
                Issues = [],
                RequiredBackupPaths = []
            });
        public Task<ModDeploymentRecoveryResult> RecoverOrphanedDeploymentAsync(
            Game game,
            Guid orphanModId,
            string destinationPath,
            CancellationToken cancellationToken = default)
        {
            RecoveryCount++;
            return Task.FromResult(RecoveryResult ?? new ModDeploymentRecoveryResult
            {
                Completed = false,
                Description = "Not supported in this test."
            });
        }
        public Task<IReadOnlyList<ModInstallRecoveryResult>> RecoverInterruptedInstallsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModInstallRecoveryResult>>([]);
        public Task<ModImportResult> InstallAsync(Mod mod, string installPath, string? targetDirectory = null,
            CancellationToken cancellationToken = default)
        {
            InstallCount++;
            InstalledModIds.Add(mod.Id);
            var result = InstallResultFactory?.Invoke(mod) ?? InstallResult;
            return result is null
                ? Task.FromException<ModImportResult>(new NotSupportedException())
                : Task.FromResult(result);
        }
        public Task<ModImportResult> InstallManagedLoaderAsync(
            Mod mod,
            string installPath,
            IReadOnlyCollection<string> confirmedExistingFiles,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ModImportResult> DisableAsync(Mod mod, CancellationToken cancellationToken = default)
        {
            DisableCount++;
            DisabledModIds.Add(mod.Id);
            var result = DisableResultFactory?.Invoke(mod) ?? DisableResult;
            return result is null
                ? Task.FromException<ModImportResult>(new NotSupportedException())
                : Task.FromResult(result);
        }
        public Task<ModImportResult> WithdrawForSafeScanAsync(Mod mod, CancellationToken cancellationToken = default) =>
            DisableAsync(mod, cancellationToken);
    }

    private sealed class StubModWarehouseService : IModWarehouseService
    {
        public string ModsDirectory => Path.GetTempPath();
        public List<Guid> StagedModIds { get; } = [];
        public int CommitCount { get; private set; }
        public int RestoreCount { get; private set; }
        public bool ThrowOnCommit { get; init; }

        public string EnsureGameFolder(Game game) => Path.Combine(ModsDirectory, game.Id.ToString("N"));
        public string EnsureModFolder(Game game, Mod mod) =>
            Path.Combine(EnsureGameFolder(game), mod.Id.ToString("N"));
        public Task<string> StoreArchiveAsync(
            Game game,
            Mod mod,
            string sourceArchivePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(sourceArchivePath);
        public void DeleteMod(Game game, Mod mod) { }
        public ModWarehouseDeletion? StageDeleteMod(Game game, Mod mod)
        {
            StagedModIds.Add(mod.Id);
            return new ModWarehouseDeletion(
                Path.Combine(EnsureModFolder(game, mod), "source"),
                Path.Combine(EnsureGameFolder(game), $".relay-delete-{Guid.NewGuid():N}"));
        }
        public void RestoreStagedModDeletion(ModWarehouseDeletion deletion) => RestoreCount++;
        public void CommitStagedModDeletion(ModWarehouseDeletion deletion)
        {
            CommitCount++;
            if (ThrowOnCommit)
                throw new IOException("Fixture archive commit failure.");
        }
        public Task<IReadOnlyDictionary<Guid, string>> MigrateAsync(
            IReadOnlyCollection<Game> games,
            IReadOnlyCollection<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
    }

    private sealed class StubModLoaderService : IModLoaderService
    {
        public required ModLoaderPreparationResult PreparationResult { get; init; }
        public required ModLoaderInstallResult InstallResult { get; init; }
        public int InstallCalls { get; private set; }
        public bool BlockUntilCancelled { get; set; }
        public TaskCompletionSource InstallStarted { get; set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<IReadOnlyCollection<string>> ConfirmedExistingFiles { get; } = [];

        public Task<ModLoaderPreparationResult> PrepareInstallAsync(
            Game game,
            Mod mod,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(PreparationResult);

        public async Task<ModLoaderInstallResult> InstallAsync(
            Game game,
            Mod mod,
            ModLoaderInstallPlan plan,
            IReadOnlyCollection<string> confirmedExistingFiles,
            CancellationToken cancellationToken = default)
        {
            InstallCalls++;
            ConfirmedExistingFiles.Add(confirmedExistingFiles.ToArray());
            InstallStarted.TrySetResult();
            if (BlockUntilCancelled)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return InstallResult;
        }
    }

    private sealed class StubGameRepository : IGameRepository
    {
        public List<Game> Games { get; } = [];

        public Task<IReadOnlyList<Game>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Game>>([.. Games]);

        public Task<bool> IsInstallPathInUseAsync(
            string installPath,
            Guid? exceptGameId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Games.Any(game =>
                game.Id != exceptGameId &&
                string.Equals(game.InstallPath, installPath, StringComparison.OrdinalIgnoreCase)));

        public Task UpsertAsync(Game game, CancellationToken cancellationToken = default)
        {
            var index = Games.FindIndex(item => item.Id == game.Id);
            if (index >= 0)
            {
                Games[index] = game;
            }
            else
            {
                Games.Add(game);
            }

            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Games.RemoveAll(game => game.Id == id) > 0);
    }

    private sealed class StubGameDetectionService : IGameDetectionService
    {
        private readonly string? _installedPath;

        public StubGameDetectionService(string? installedPath = null) =>
            _installedPath = installedPath;

        public Task<GameDetectionResult?> FindInstalledSteamGameAsync(
            string appId, CancellationToken cancellationToken = default) =>
            Task.FromResult<GameDetectionResult?>(_installedPath is null
                ? null
                : new GameDetectionResult
                {
                    InstallPath = _installedPath,
                    SuggestedName = "THE FINALS",
                    Platform = "Steam",
                    SourceAppId = appId,
                    IsRecognized = true
                });

        public Task<GameDetectionResult> DetectAsync(
            string path,
            CancellationToken cancellationToken = default)
        {
            if (!Directory.Exists(path) && !File.Exists(path))
            {
                throw new DirectoryNotFoundException("Nie znaleziono folderu ani pliku gry.");
            }

            var installPath = Directory.Exists(path) ? path : Path.GetDirectoryName(path)!;
            return Task.FromResult(new GameDetectionResult
            {
                InstallPath = Path.GetFullPath(installPath),
                SuggestedName = Path.GetFileName(installPath),
                Platform = "Inna / ręczna",
                IsRecognized = false,
                StatusMessage = "Test detection."
            });
        }
    }

    private sealed class StubGameIconService : IGameIconService
    {
        public List<string?> BannerRequests { get; } = [];
        public TaskCompletionSource<string?> BannerRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string?> GetSteamBannerAsync(string? appId, CancellationToken cancellationToken = default)
        {
            BannerRequests.Add(appId);
            BannerRequested.TrySetResult(appId);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> SaveBestIconAsync(
            Guid draftId,
            GameDetectionResult detection,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string> ImportImageAsync(
            Guid draftId,
            string imagePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(imagePath);

        public Task DeleteAsync(string? iconPath, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StubGameCatalog : IGameCatalog
    {
        public IReadOnlyList<CatalogGame> Games { get; init; } = [];
        public Task<IReadOnlyList<CatalogGame>> SearchAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(Games);

        public Task<int?> GetReleaseYearAsync(
            string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(null);
    }

    private sealed class StubGameFolderOpener : IGameFolderOpener
    {
        public Task OpenAsync(string path, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StubAppDataPaths : IAppDataPaths
    {
        public string RootDirectory => Path.GetTempPath();
        public string DatabasePath => Path.Combine(RootDirectory, "Relay.Tests.db");
        public string ShieldDirectory => Path.Combine(RootDirectory, "Relay.Tests.Shield");
        public string ShieldDatabasePath => Path.Combine(ShieldDirectory, "shield.db");
        public string GameIconsDirectory => Path.Combine(RootDirectory, "Relay.Tests.GameIcons");
        public string ModsDirectory => Path.Combine(RootDirectory, "Relay.Tests.Mods");
        public string LoadersDirectory => Path.Combine(RootDirectory, "Relay.Tests.Loaders");
        public string BackupsDirectory => Path.Combine(RootDirectory, "Relay.Tests.Backups");
        public string RestoreDirectory => Path.Combine(RootDirectory, "Relay.Tests.Restore");
        public void EnsureDirectories() { }
    }

    private sealed class StubOperationLogger : IOperationLogger
    {
        public Task WriteAsync(string level, string message, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StubErrorHandler : IErrorHandler
    {
        public List<Exception> Exceptions { get; } = [];

        public Task HandleAsync(
            Exception exception,
            string context,
            CancellationToken cancellationToken = default)
        {
            Exceptions.Add(exception);
            return Task.CompletedTask;
        }
    }
}
