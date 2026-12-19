using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Relay.App.Controls;
using Relay.App.Services;
using Relay.App.ViewModels;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Xml.Linq;
using Xunit;

namespace Relay.Tests.Interface;

public sealed class NavigationAndEngineTests
{
    [Theory]
    [InlineData(ConnectPlatformOperationStatus.TimedOut, true)]
    [InlineData(ConnectPlatformOperationStatus.NotFound, false)]
    public void ConnectDetectionRetriesTransientTimeoutsButNotDefinitiveAbsence(
        ConnectPlatformOperationStatus status,
        bool expected)
    {
        var method = typeof(MainWindowViewModel).GetMethod(
            "ShouldRetryConnectDetection",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Assert.Equal(expected, method.Invoke(null, [status]));
    }

    [Fact]
    public async Task ModLibraryScroll_CollapsesHeaderAndRestoresItAtTop()
    {
        var viewModel = CreateViewModel();
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        Assert.Equal(249, viewModel.ModLibraryHeaderHeight);
        Assert.Equal(1, viewModel.ModLibraryHeaderOpacity);
        Assert.False(viewModel.IsModLibraryHeaderCollapsed);

        viewModel.ModLibraryScrollOffset = new Vector(0, 100);
        Assert.Equal(149, viewModel.ModLibraryHeaderHeight);
        Assert.Equal(-100, viewModel.ModLibraryHeaderTranslation);
        Assert.InRange(viewModel.ModLibraryHeaderOpacity, 0.35, 0.36);
        Assert.Contains(nameof(viewModel.GameArtworkOpacity), changes);
        Assert.Contains(nameof(viewModel.IsModLibraryHeaderCollapsed), changes);

        viewModel.ModLibraryScrollOffset = new Vector(0, 208);
        Assert.False(viewModel.IsModLibraryHeaderCollapsed);
        viewModel.ModLibraryScrollOffset = new Vector(0, 209);
        Assert.True(viewModel.IsModLibraryHeaderCollapsed);
        viewModel.ModLibraryScrollOffset = new Vector(0, 300);
        Assert.Equal(40, viewModel.ModLibraryHeaderHeight);
        Assert.Equal(0, viewModel.ModLibraryHeaderOpacity);
        Assert.Equal(-155, viewModel.ModLibraryHeaderTranslation);

        viewModel.ModLibraryScrollOffset = default;
        Assert.Equal(249, viewModel.ModLibraryHeaderHeight);
        Assert.Equal(1, viewModel.ModLibraryHeaderOpacity);
        Assert.False(viewModel.IsModLibraryHeaderCollapsed);
        Assert.Equal(0, viewModel.ModLibraryHeaderTranslation);

        viewModel.ModLibraryScrollOffset = new Vector(0, 100);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(new Game
        {
            Name = "Game", InstallPath = Path.GetTempPath(), EngineStatus = "GE"
        }));
        Assert.Equal(default, viewModel.ModLibraryScrollOffset);
        viewModel.StopModScanMonitor();
    }

    [Fact]
    public async Task ReopeningSameModLibraryPreservesSearchAndScrollButSwitchingGamesResetsThem()
    {
        var viewModel = CreateViewModel();
        var game = new Game
        {
            Id = Guid.NewGuid(),
            Name = "Game",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "GE"
        };
        try
        {
            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(game));
            viewModel.ModSearchText = "keep this search";
            viewModel.ModLibraryScrollOffset = new Vector(0, 187);
            viewModel.CloseModLibraryCommand.Execute(null);

            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(game));

            Assert.Equal("keep this search", viewModel.ModSearchText);
            Assert.Equal(new Vector(0, 187), viewModel.ModLibraryScrollOffset);

            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(game with
            {
                Id = Guid.NewGuid(),
                Name = "Other game"
            }));

            Assert.Equal(string.Empty, viewModel.ModSearchText);
            Assert.Equal(default, viewModel.ModLibraryScrollOffset);
        }
        finally
        {
            viewModel.StopModScanMonitor();
        }
    }

    [Fact]
    public async Task ModLibraryShowsDistinctEmptyLibraryAndNoSearchResultsStates()
    {
        var gameId = Guid.NewGuid();
        var repository = new StubModRepository();
        await repository.UpsertAsync(new Mod { GameId = gameId, Name = "Known mod" });
        var viewModel = CreateViewModel(modRepository: repository);
        try
        {
            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(new Game
            {
                Id = gameId,
                Name = "Game with mods",
                InstallPath = Path.GetTempPath(),
                EngineStatus = "GE"
            }));

            Assert.False(viewModel.IsModLibraryEmpty);
            Assert.False(viewModel.IsModSearchEmpty);
            viewModel.ModSearchText = "missing";
            Assert.Empty(viewModel.ModLibraryItems);
            Assert.True(viewModel.IsModSearchEmpty);
            Assert.Contains("missing", viewModel.ModSearchEmptyMessage, StringComparison.OrdinalIgnoreCase);

            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(new Game
            {
                Id = Guid.NewGuid(),
                Name = "Empty game",
                InstallPath = Path.GetTempPath(),
                EngineStatus = "GE"
            }));

            Assert.True(viewModel.IsModLibraryEmpty);
            Assert.False(viewModel.IsModSearchEmpty);
        }
        finally
        {
            viewModel.StopModScanMonitor();
        }
    }

    [Fact]
    public async Task BagFailuresDoNotExposeTechnicalMessagesToTheMainInterface()
    {
        var technicalMessage = "SQLite error at C:\\private\\relay.db";
        var errors = new StubErrorHandler();
        var bagService = new StubBagService
        {
            CreateFailure = new IOException(technicalMessage),
            ActivationResult = new BagActivationResult
            {
                Success = false,
                RollbackCompleted = false,
                ErrorMessage = technicalMessage
            }
        };
        var viewModel = CreateViewModel(bagService: bagService, errorHandler: errors);
        var gameId = Guid.NewGuid();
        viewModel.SelectedGame = new GameCardViewModel(new Game
        {
            Id = gameId,
            Name = "Fixture",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "GE"
        });
        viewModel.BagName = "Test BAG";

        await viewModel.SaveBagCommand.ExecuteAsync(null);

        Assert.Contains("DIAGNOSTICS", viewModel.BagValidationMessage);
        Assert.DoesNotContain(technicalMessage, viewModel.BagValidationMessage);
        Assert.Same(bagService.CreateFailure, Assert.Single(errors.Exceptions));

        var bag = new BagCardViewModel(new Bag
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            Name = "Test BAG",
            Mods = [],
            CreatedAt = DateTimeOffset.UtcNow,
            ModifiedAt = DateTimeOffset.UtcNow
        });
        await viewModel.ToggleBagActiveCommand.ExecuteAsync(bag);

        var notification = Assert.Single(viewModel.Notifications);
        Assert.Contains("DIAGNOSTICS", notification.Message);
        Assert.DoesNotContain(technicalMessage, notification.Message);
        Assert.Contains("przywrócenia poprzedniego stanu", notification.Message);
    }

    [Fact]
    public void ScrollBlur_TracksToolbarBounds()
    {
        var boundary = new ScrollBlurBoundaryConverter();
        var bounds = new Rect(0, 250, 900, 85);
        Assert.Equal(new RelativePoint(0, 323, RelativeUnit.Absolute),
            boundary.Convert(bounds, typeof(RelativePoint), "top-start", CultureInfo.InvariantCulture));
        Assert.Equal(new RelativePoint(0, 343, RelativeUnit.Absolute),
            boundary.Convert(bounds, typeof(RelativePoint), "top-end", CultureInfo.InvariantCulture));
        var viewportBounds = new Rect(0, 0, 900, 600);
        Assert.Equal(new RelativePoint(0, 580, RelativeUnit.Absolute),
            boundary.Convert(viewportBounds, typeof(RelativePoint), "bottom-start", CultureInfo.InvariantCulture));
        Assert.Equal(new RelativePoint(0, 600, RelativeUnit.Absolute),
            boundary.Convert(viewportBounds, typeof(RelativePoint), "bottom-end", CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ScrollBlur_BlursNearbyCardsWithoutReducingExistingFocusBlur()
    {
        Assert.Equal(0, ScrollCardBlurConverter.CalculateRadius(200, 40, 100, 600, 0, true));
        Assert.Equal(2.5, ScrollCardBlurConverter.CalculateRadius(130, 40, 100, 600, 0, true));
        Assert.Equal(5, ScrollCardBlurConverter.CalculateRadius(100, 40, 100, 600, 0, true));
        Assert.Equal(7, ScrollCardBlurConverter.CalculateRadius(130, 40, 100, 600, 7, true));
        Assert.Equal(0, ScrollCardBlurConverter.CalculateRadius(100, 40, 100, 600, 0, false));
        Assert.Equal(7, ScrollCardBlurConverter.CalculateRadius(100, 40, 100, 600, 7, false));
        Assert.Equal(0, ScrollCardBlurConverter.CalculateRadius(500, 40, 100, 600, 0, false));
        Assert.Equal(2.5, ScrollCardBlurConverter.CalculateRadius(530, 40, 100, 600, 0, false));
        Assert.Equal(5, ScrollCardBlurConverter.CalculateRadius(560, 40, 100, 600, 0, false));
        Assert.Equal(7, ScrollCardBlurConverter.CalculateRadius(560, 40, 100, 600, 7, false));
    }

    [Fact]
    public void ScrollBlur_UsesCurrentOffsetBeforeScrollLayoutCatchesUp()
    {
        var card = new Border { Height = 40 };
        var content = new StackPanel { Children = { new Border { Height = 200 }, card } };
        var presenter = new ScrollContentPresenter { Content = content };
        var toolbar = new Border { Height = 112, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var viewport = new Grid { Children = { presenter, toolbar } };
        presenter.UpdateChild();
        viewport.Measure(new Size(400, 400));
        viewport.Arrange(new Rect(0, 0, 400, 400));

        var converter = new ScrollCardBlurConverter();
        BlurEffect Convert(double offset, bool collapsed) => Assert.IsType<BlurEffect>(converter.Convert(
            [new Vector(0, offset), card, toolbar, viewport, 0d, card.Bounds, content, toolbar.Bounds, collapsed, viewport.Bounds],
            typeof(IEffect), null, CultureInfo.InvariantCulture));

        Assert.Equal(0, Convert(0, false).Radius);
        Assert.Equal(0, Convert(125, false).Radius);
        Assert.Equal(5, Convert(125, true).Radius);
        Assert.Equal(0, Convert(0, false).Radius);

        viewport.Measure(new Size(400, 260));
        viewport.Arrange(new Rect(0, 0, 400, 260));
        Assert.InRange(Convert(0, false).Radius, 3.33, 3.34);
        viewport.Measure(new Size(400, 400));
        viewport.Arrange(new Rect(0, 0, 400, 400));
        Assert.Equal(0, Convert(0, false).Radius);
    }

    [Fact]
    public void BagScrollBlur_IsLightAndOnlyAppliesNearScrollableEdges()
    {
        Assert.Equal(0, ScrollViewportEdgeBlurConverter.CalculateRadius(4, 60, 400, 400, 0));
        Assert.Equal(0, ScrollViewportEdgeBlurConverter.CalculateRadius(4, 60, 400, 1000, 0));
        Assert.Equal(1.5, ScrollViewportEdgeBlurConverter.CalculateRadius(0, 60, 400, 1000, 100));
        Assert.Equal(0, ScrollViewportEdgeBlurConverter.CalculateRadius(100, 60, 400, 1000, 100));
        Assert.Equal(1.5, ScrollViewportEdgeBlurConverter.CalculateRadius(350, 60, 400, 1000, 100));
        Assert.Equal(0, ScrollViewportEdgeBlurConverter.CalculateRadius(340, 60, 400, 1000, 600));
    }

    [Fact]
    public void BagScrollBlur_UsesCurrentOffsetAndRespondsToViewportSize()
    {
        var card = new Border { Height = 40 };
        var content = new StackPanel { Children = { new Border { Height = 200 }, card } };
        var presenter = new ScrollContentPresenter { Content = content };
        var viewport = new Grid { Children = { presenter } };
        presenter.UpdateChild();
        viewport.Measure(new Size(400, 400));
        viewport.Arrange(new Rect(0, 0, 400, 400));
        var converter = new ScrollViewportEdgeBlurConverter();

        BlurEffect Convert(double offset, double height) => Assert.IsType<BlurEffect>(converter.Convert(
            [new Vector(0, offset), card, content, viewport, card.Bounds, viewport.Bounds,
             new Size(400, 1000), new Size(400, height)], typeof(IEffect), null, CultureInfo.InvariantCulture));

        Assert.Equal(0, Convert(0, 400).Radius);
        Assert.Equal(1.5, Convert(200, 400).Radius);
        Assert.Equal(1.5, Convert(0, 220).Radius);
        Assert.Equal(0, Convert(0, 400).Radius);
    }

    [Fact]
    public void ScrollEdgeBlur_UsesOuterViewportForNestedScrollableContent()
    {
        var item = new Border { Height = 20 };
        var inner = new ScrollContentPresenter { Content = item };
        inner.UpdateChild();
        var content = new StackPanel { Children = { new Border { Height = 200 }, inner } };
        var outer = new ScrollContentPresenter { Content = content };
        var viewport = new Grid { Children = { outer } };
        outer.UpdateChild();
        viewport.Measure(new Size(400, 400));
        viewport.Arrange(new Rect(0, 0, 400, 400));
        var converter = new ScrollViewportEdgeBlurConverter();

        var effect = Assert.IsType<BlurEffect>(converter.Convert(
            [new Vector(0, 200), item, content, viewport, item.Bounds, viewport.Bounds,
             new Size(400, 1000), new Size(400, 400)], typeof(IEffect), null, CultureInfo.InvariantCulture));

        Assert.Equal(1.5, effect.Radius);
    }

    [Fact]
    public void BagScrollFade_TracksHiddenContentAndKeepsListEndsVisible()
    {
        var converter = new ScrollViewportEdgeFadeConverter();
        LinearGradientBrush Convert(double offset, double viewport, double extent) =>
            Assert.IsType<LinearGradientBrush>(converter.Convert(
                [new Vector(0, offset), new Size(400, viewport), new Size(400, extent)],
                typeof(IBrush), null, CultureInfo.InvariantCulture));

        var start = Convert(0, 400, 1000);
        Assert.Equal(255, start.GradientStops[0].Color.A);
        Assert.Equal(0, start.GradientStops[3].Color.A);
        var middle = Convert(100, 400, 1000);
        Assert.Equal(0, middle.GradientStops[0].Color.A);
        Assert.Equal(0, middle.GradientStops[3].Color.A);
        Assert.Equal(0.06, middle.GradientStops[1].Offset, 3);
        var end = Convert(600, 400, 1000);
        Assert.Equal(0, end.GradientStops[0].Color.A);
        Assert.Equal(255, end.GradientStops[3].Color.A);
        var shortList = Convert(0, 40, 40);
        Assert.Equal(255, shortList.GradientStops[0].Color.A);
        Assert.Equal(255, shortList.GradientStops[3].Color.A);
        Assert.Equal(0.5, shortList.GradientStops[1].Offset);
        Assert.Equal(128, Convert(12, 400, 1000).GradientStops[0].Color.A);
    }

    [Fact]
    public void BagCardIcon_UsesTheSharedCardHoverGlow()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "ModLibraryView.axaml"));
        var theme = XDocument.Load(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var bag = Assert.Single(view.Descendants(avalonia + "DataTemplate"),
            element => (string?)element.Attribute(xaml + "DataType") == "vm:BagCardViewModel");
        var card = Assert.Single(bag.Descendants(avalonia + "Border"),
            element => ((string?)element.Attribute("Classes"))?.Split(' ').Contains("game-card") == true);
        var icon = Assert.Single(card.Descendants(avalonia + "Border"),
            element => (string?)element.Attribute("Classes") == "game-icon-glow");
        Assert.Contains(icon.Descendants(avalonia + "Image"),
            element => (string?)element.Attribute("Source") == "avares://Relay.App/Assets/bag-icon.png");
        var hover = Assert.Single(theme.Descendants(avalonia + "Style"),
            element => (string?)element.Attribute("Selector") == "Border.game-card:pointerover Border.game-icon-glow");
        Assert.Contains(hover.Elements(avalonia + "Setter"),
            element => (string?)element.Attribute("Property") == "BoxShadow");
    }

    [Fact]
    public async Task BagCommands_CreateAndEditPersistAcrossNewViewModel()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        MainWindowViewModel? restarted = null;
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var operations = new GameOperationState();
            var configuration = new ModConfigurationService(
                paths, games, mods, new StubModLibraryService(), new CleanBagShieldResults(),
                new NotRunningGameDetector(), operations);
            var service = new BagService(new SqliteBagRepository(paths), mods,
                new SqliteModLoadOrderRepository(paths), configuration,
                gameOperations: operations);
            var game = new Game { Name = "Game", InstallPath = root, EngineStatus = "GE" };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "mod");
            var mod = new Mod { GameId = game.Id, Name = "Mod", Version = "1.0", ArchivePath = archive, Status = "AKTYWNY" };
            await mods.UpsertAsync(mod);

            viewModel = CreateViewModel(modRepository: mods, bagService: service);
            var gameCard = new GameCardViewModel(game);
            await viewModel.OpenModLibraryCommand.ExecuteAsync(gameCard);
            var notifications = new List<string?>();
            viewModel.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
            await viewModel.OpenBagCreatorCommand.ExecuteAsync(null);
            Assert.Equal(1, viewModel.BagEnabledCount);
            Assert.Contains(nameof(viewModel.BagEnabledCount), notifications);
            viewModel.BagName = "Original";
            viewModel.ToggleBagModSelectionCommand.Execute(Assert.Single(viewModel.BagModSelections));
            await viewModel.SaveBagCommand.ExecuteAsync(null);
            Assert.False(viewModel.IsBagModalOpen);
            var card = Assert.Single(viewModel.BagLibraryItems);
            Assert.False(card.IsActive);
            Assert.False(Assert.Single(card.Mods).IsActive);
            Assert.Equal("AKTYWNY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);

            viewModel.ToggleBagOptionsCommand.Execute(card);
            Assert.True(card.IsOptionsOpen);
            viewModel.CloseBagOptions(card);
            Assert.False(card.IsOptionsOpen);
            Assert.False(card.IsFocused);
            Assert.Null(viewModel.SelectedBag);
            viewModel.ToggleBagOptionsCommand.Execute(card);
            Assert.True(card.IsOptionsOpen);

            notifications.Clear();
            await viewModel.OpenBagSettingsCommand.ExecuteAsync(card);
            Assert.False(card.IsOptionsOpen);
            Assert.False(card.IsFocused);
            Assert.Same(card, viewModel.SelectedBag);
            Assert.Equal("Edytuj BAG", viewModel.BagModalTitle);
            Assert.Equal("ZMIEŃ BAG", viewModel.BagModalActionText);
            Assert.Contains(nameof(viewModel.BagModalActionText), notifications);
            viewModel.BagName = "Edited";
            viewModel.ToggleBagModSelectionCommand.Execute(Assert.Single(viewModel.BagModSelections));
            await viewModel.SaveBagCommand.ExecuteAsync(null);
            Assert.False(viewModel.IsBagModalOpen);
            card = Assert.Single(viewModel.BagLibraryItems);
            Assert.Equal("Edited", card.Name);
            Assert.True(Assert.Single(card.Mods).IsActive);
            Assert.Equal("AKTYWNY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);

            await viewModel.ToggleBagActiveCommand.ExecuteAsync(card);
            Assert.False(viewModel.IsAnyModalOpen);
            Assert.Same(card, Assert.Single(viewModel.BagLibraryItems));
            Assert.True(card.IsActive);
            Assert.True(Assert.Single(await service.GetByGameAsync(game.Id)).IsActive);
            await viewModel.ToggleBagActiveCommand.ExecuteAsync(card);
            Assert.False(viewModel.IsAnyModalOpen);
            Assert.Same(card, Assert.Single(viewModel.BagLibraryItems));
            Assert.False(card.IsActive);
            Assert.Equal("AKTYWNY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);

            viewModel.ToggleBagOptionsCommand.Execute(card);
            viewModel.OpenDeleteBagConfirmationCommand.Execute(card);
            Assert.False(card.IsOptionsOpen);
            Assert.False(card.IsFocused);
            Assert.Same(card, viewModel.SelectedBag);
            Assert.True(viewModel.IsDeleteBagConfirmationOpen);
            viewModel.CloseModalCommand.Execute(null);

            restarted = CreateViewModel(modRepository: new SqliteModRepository(paths),
                bagService: new BagService(
                    new SqliteBagRepository(paths),
                    new SqliteModRepository(paths),
                    new SqliteModLoadOrderRepository(paths),
                    gameOperations: operations));
            await restarted.OpenModLibraryCommand.ExecuteAsync(gameCard);
            var persisted = Assert.Single(restarted.BagLibraryItems);
            Assert.Equal(card.Id, persisted.Id);
            Assert.Equal("Edited", persisted.Name);
            Assert.True(Assert.Single(persisted.Mods).IsActive);
            Assert.False(persisted.IsActive);

            var other = await service.CreateAsync(game.Id, "ZZZ", Array.Empty<Guid>());
            var otherCard = new BagCardViewModel(other);
            viewModel.BagLibraryItems.Insert(0, otherCard);
            await viewModel.ToggleBagActiveCommand.ExecuteAsync(card);
            Assert.False(viewModel.IsAnyModalOpen);
            Assert.Same(otherCard, viewModel.BagLibraryItems[0]);
            Assert.Same(card, viewModel.BagLibraryItems[1]);
            Assert.True(card.IsActive);
            await viewModel.ToggleBagActiveCommand.ExecuteAsync(card);
            Assert.False(viewModel.IsAnyModalOpen);
            Assert.False(card.IsActive);
            await service.DeleteAsync(other.Id);

            Assert.True(await mods.DeleteAsync(mod.Id));
            await viewModel.OpenModLibraryCommand.ExecuteAsync(gameCard);
            await viewModel.OpenBagSettingsCommand.ExecuteAsync(Assert.Single(viewModel.BagLibraryItems));
            var removed = Assert.Single(viewModel.BagModSelections);
            Assert.True(removed.IsMissing);
            viewModel.ToggleBagModSelectionCommand.Execute(removed);
            viewModel.BagName = "Edited again";
            await viewModel.SaveBagCommand.ExecuteAsync(null);
            Assert.False(viewModel.IsBagModalOpen);
            var saved = Assert.Single(await service.GetByGameAsync(game.Id));
            Assert.Equal("Edited again", saved.Name);
            Assert.Equal(BagModState.Removed, Assert.Single(saved.Mods).State);
            Assert.False(saved.Mods.Single().IsActive);
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            restarted?.StopModScanMonitor();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FreshViewModelShowsPersistedActiveBagAndModAfterRestart()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? restarted = null;
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bagRepository = new SqliteBagRepository(paths);
            var operations = new GameOperationState();
            var game = new Game
            {
                Name = "Restart fixture",
                InstallPath = root,
                EngineStatus = "GE"
            };
            await games.UpsertAsync(game);

            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "clean fixture");
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Active mod",
                ArchivePath = archive,
                Status = "WYŁĄCZONY"
            };
            await mods.UpsertAsync(mod);

            var library = new StubModLibraryService
            {
                InstallResultFactory = item => ImportResult(item, "AKTYWNY"),
                DisableResultFactory = item => ImportResult(item, "WYŁĄCZONY")
            };
            var configuration = new ModConfigurationService(
                paths,
                games,
                mods,
                library,
                new CleanBagShieldResults(),
                new NotRunningGameDetector(),
                operations);
            var bags = new BagService(
                bagRepository,
                mods,
                configuration: configuration,
                gameOperations: operations);
            var bag = await bags.CreateAsync(
                game.Id,
                "Persisted active BAG",
                [new BagModSelection { ModId = mod.Id, IsActive = true }]);
            var activation = await bags.ActivateAsync(game.Id, bag.Id);
            Assert.True(activation.Success, activation.ErrorMessage);

            var restartedMods = new SqliteModRepository(paths);
            var restartedBags = new BagService(
                new SqliteBagRepository(paths),
                restartedMods,
                new SqliteModLoadOrderRepository(paths),
                gameOperations: new GameOperationState());
            restarted = CreateViewModel(
                modRepository: restartedMods,
                bagService: restartedBags);
            await restarted.InitializeAsync();
            restarted.Games.Clear();
            restarted.Games.Add(new GameCardViewModel(game));
            await restarted.OpenModLibraryCommand.ExecuteAsync(
                Assert.Single(restarted.Games));

            var persistedBag = Assert.Single(restarted.BagLibraryItems);
            Assert.Equal(bag.Id, persistedBag.Id);
            Assert.True(persistedBag.IsActive);
            Assert.True(Assert.Single(persistedBag.Mods).IsActive);
            var persistedMod = Assert.Single(restarted.ModLibraryItems);
            Assert.Equal(mod.Id, persistedMod.Id);
            Assert.Equal("AKTYWNY", persistedMod.Status);
            Assert.Equal(
                "AKTYWNY",
                Assert.Single(await restartedMods.GetByGameAsync(game.Id)).Status);
        }
        finally
        {
            restarted?.StopModScanMonitor();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagToggleRefreshesModCardsAndDoesNotNotifyForSuccessfulSwitches()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var game = new Game { Name = "Game", InstallPath = root, EngineStatus = "GE" };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "fixture");
            var mod = new Mod { GameId = game.Id, Name = "Mod", ArchivePath = archive, Status = "WYŁĄCZONY" };
            await mods.UpsertAsync(mod);
            ModImportResult Result(Mod item, string status) => new()
            {
                Name = item.Name, ArchivePath = item.ArchivePath!, ArchiveSize = item.ArchiveSize,
                Format = item.Format, ModType = item.ModType, Status = status, CopiedFiles = [], BackupFiles = []
            };
            var library = new StubModLibraryService
            {
                InstallResultFactory = item => Result(item, "AKTYWNY"),
                DisableResultFactory = item => Result(item, "WYŁĄCZONY")
            };
            var shield = new CleanBagShieldResults();
            var operations = new GameOperationState();
            var configuration = new ModConfigurationService(
                paths, games, mods, library, shield, new NotRunningGameDetector(), operations);
            var bags = new BagService(
                new SqliteBagRepository(paths), mods, configuration: configuration, gameOperations: operations);
            await bags.CreateAsync(game.Id, "BAG", [new BagModSelection { ModId = mod.Id, IsActive = true }]);
            viewModel = CreateViewModel(modRepository: mods, modLibraryService: library, bagService: bags);
            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(game));
            var modCard = Assert.Single(viewModel.ModLibraryItems);
            var bagCard = Assert.Single(viewModel.BagLibraryItems);
            Assert.Equal("WYŁĄCZONY", modCard.Status);

            await viewModel.ToggleBagActiveCommand.ExecuteAsync(bagCard);

            Assert.Equal("AKTYWNY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
            Assert.Equal("AKTYWNY", modCard.Status);
            Assert.True(bagCard.IsActive);

            await viewModel.ToggleBagActiveCommand.ExecuteAsync(bagCard);

            Assert.Equal("WYŁĄCZONY", Assert.Single(await mods.GetByGameAsync(game.Id)).Status);
            Assert.Equal("WYŁĄCZONY", modCard.Status);
            Assert.False(bagCard.IsActive);
            Assert.Equal(1, library.InstallCount);
            Assert.Equal(1, library.DisableCount);
            Assert.DoesNotContain(viewModel.Notifications,
                item => item.Title is "BAG aktywny" or "BAG dezaktywowany");
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagCommands_BlockedActivationReportsFailureWithoutConfirmation()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var games = new SqliteGameRepository(paths);
            var mods = new SqliteModRepository(paths);
            var bags = new BagService(
                new SqliteBagRepository(paths), mods, gameOperations: new GameOperationState());
            var game = new Game { Name = "Game", InstallPath = root, EngineStatus = "GE" };
            await games.UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "fixture");
            var mod = new Mod { GameId = game.Id, Name = "Mod", ArchivePath = archive, Status = "WYŁĄCZONY" };
            await mods.UpsertAsync(mod);
            var bag = await bags.CreateAsync(game.Id, "BAG", [new BagModSelection { ModId = mod.Id, IsActive = true }]);
            File.Delete(archive);
            viewModel = CreateViewModel(modRepository: mods, bagService: bags);
            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(game));

            var card = Assert.Single(viewModel.BagLibraryItems);
            await viewModel.ToggleBagActiveCommand.ExecuteAsync(card);

            Assert.False(viewModel.IsAnyModalOpen);
            Assert.False(card.IsActive);
            Assert.False((await bags.GetByGameAsync(game.Id)).Single(item => item.Id == bag.Id).IsActive);
            Assert.Contains(viewModel.Notifications, notification => notification.Title == "Nie przełączono BAG-a"
                && notification.Message.Contains("archiwum", StringComparison.OrdinalIgnoreCase));
            await viewModel.ToggleBagActiveCommand.ExecuteAsync(card);
            Assert.Single(viewModel.Notifications, notification => notification.Title == "Nie przełączono BAG-a");
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BagCommands_ValidationAndStorageErrorsKeepDialogOpen()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var mods = new SqliteModRepository(paths);
            var errors = new StubErrorHandler();
            viewModel = CreateViewModel(modRepository: mods, errorHandler: errors,
                bagService: new BagService(new SqliteBagRepository(paths), mods));
            viewModel.SelectedGame = new GameCardViewModel(new Game { Name = "Unregistered", InstallPath = root });
            await viewModel.OpenBagCreatorCommand.ExecuteAsync(null);
            await viewModel.SaveBagCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsBagModalOpen);
            Assert.Contains("nazwę", viewModel.BagValidationMessage);

            viewModel.BagName = new string('a', 101);
            await viewModel.SaveBagCommand.ExecuteAsync(null);
            Assert.Contains("100", viewModel.BagValidationMessage);
            Assert.Empty(errors.Exceptions);

            viewModel.BagName = "Valid";
            await viewModel.SaveBagCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsBagModalOpen);
            Assert.Contains("Nie udało się zapisać", viewModel.BagValidationMessage);
            Assert.Single(errors.Exceptions);
            Assert.Empty(viewModel.BagLibraryItems);
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModImportSchedulesConnectDetectionAfterSuccessfulSaveWithoutWaitingForIt()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var archivePath = Path.Combine(root, "preview-name.zip");
            await File.WriteAllTextAsync(archivePath, "archive");
            var game = new Game { Name = "Fixture Game", InstallPath = root };
            var mods = new StubModRepository();
            var connect = new RecordingConnectService(mods);
            var backgroundTasks = new QueuedBackgroundTaskRunner();
            viewModel = CreateViewModel(
                completion: TimeSpan.FromMilliseconds(1),
                modRepository: mods,
                modLibraryService: new StubModLibraryService(),
                connectService: connect,
                backgroundTaskRunner: backgroundTasks,
                modDependencyCheckService: new StubModDependencyCheckService());
            viewModel.SelectedGame = new GameCardViewModel(game);

            var imported = await viewModel.ImportModArchiveAsync(archivePath);

            Assert.True(imported);
            Assert.Single(mods.Mods);
            Assert.Equal(1, connect.FindMatchesCount);
            Assert.Single(backgroundTasks.Queued);

            await backgroundTasks.RunNextAsync();

            Assert.Equal(2, connect.FindMatchesCount);
            Assert.Equal(game.Id, Assert.IsType<ConnectDetectionInput>(connect.LastInput).GameId);
            Assert.Equal(mods.Mods.Single().Id, connect.LastInput!.ModId);
            Assert.Equal("preview-name.zip", connect.LastInput.ArchiveFileName);
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModImportAutomaticallyActivatesAfterPreflightPasses()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var archivePath = Path.Combine(root, "safe-mod.zip");
            await File.WriteAllTextAsync(archivePath, "archive");
            var game = new Game { Name = "Fixture Game", InstallPath = root };
            var modId = Guid.NewGuid();
            var repository = new StubModRepository();
            var library = new StubModLibraryService
            {
                ImportResult = new ModImportResult
                {
                    ModId = modId,
                    Name = "Safe mod",
                    ArchivePath = archivePath,
                    ArchiveSize = 7,
                    Format = "ZIP",
                    ModType = "Fixture",
                    Status = "NIEZAINSTALOWANY",
                    CopiedFiles = [],
                    BackupFiles = []
                },
                InstallResultFactory = mod => ImportResult(mod, "AKTYWNY")
            };
            viewModel = CreateViewModel(
                modRepository: repository,
                modLibraryService: library,
                modShieldResults: new CleanBagShieldResults(),
                modConflictCheckService: new StubModConflictCheckService
                {
                    CurrentCheck = new ModConflictCheckRecord
                    {
                        GameId = game.Id,
                        Status = ModConflictCheckStatus.Clean,
                        CheckedAt = DateTimeOffset.UtcNow,
                        Snapshot = "clean"
                    }
                });
            viewModel.SelectedGame = new GameCardViewModel(game);

            var imported = await viewModel.ImportModArchiveAsync(archivePath);

            Assert.True(imported);
            Assert.Equal(1, library.InstallCount);
            Assert.Equal("AKTYWNY", Assert.Single(repository.Mods).Status);
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModImportLeavesModInactiveWhenConfirmedConflictWouldBeCreated()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var archivePath = Path.Combine(root, "conflicting-mod.zip");
            await File.WriteAllTextAsync(archivePath, "archive");
            var game = new Game { Name = "Fixture Game", InstallPath = root };
            var modId = Guid.NewGuid();
            var activeMod = new Mod
            {
                GameId = game.Id,
                Name = "Active mod",
                Status = "AKTYWNY"
            };
            var repository = new StubModRepository();
            repository.Mods.Add(activeMod);
            var library = new StubModLibraryService
            {
                ImportResult = new ModImportResult
                {
                    ModId = modId,
                    Name = "Conflicting mod",
                    ArchivePath = archivePath,
                    ArchiveSize = 7,
                    Format = "ZIP",
                    ModType = "Fixture",
                    Status = "NIEZAINSTALOWANY",
                    CopiedFiles = [],
                    BackupFiles = []
                },
                InstallResultFactory = mod => ImportResult(mod, "AKTYWNY")
            };
            viewModel = CreateViewModel(
                modRepository: repository,
                modLibraryService: library,
                modShieldResults: new CleanBagShieldResults(),
                modConflictCheckService: new StubModConflictCheckService
                {
                    CurrentCheck = new ModConflictCheckRecord
                    {
                        GameId = game.Id,
                        Status = ModConflictCheckStatus.Potential,
                        CheckedAt = DateTimeOffset.UtcNow,
                        Snapshot = "candidate-conflict",
                        Findings =
                        [
                            new ModConflictCheckFinding
                            {
                                EdgeId = Guid.NewGuid(),
                                ModIds = [modId, activeMod.Id],
                                State = ModConflictState.PotentialConflict,
                                Reason = "Different files target the same path.",
                                ProblemPaths = ["BepInEx/plugins/shared.dll"],
                                Severity = ModConflictSeverity.Major,
                                Confidence = ModConflictConfidence.High,
                                Source = "FileIndex",
                                Scope = ModConflictScope.Potential,
                                IsActiveConflict = false
                            }
                        ]
                    }
                });
            viewModel.SelectedGame = new GameCardViewModel(game);

            var imported = await viewModel.ImportModArchiveAsync(archivePath);

            Assert.True(imported);
            Assert.Equal(0, library.InstallCount);
            Assert.Equal("NIEZAINSTALOWANY", repository.Mods.Single(mod => mod.Id == modId).Status);
            Assert.Contains(viewModel.Notifications, notification =>
                notification.Title == "Zablokowano aktywację moda"
                && notification.Message.Contains("potwierdzony konflikt", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ModImportLeavesModInactiveWhenRequiredDependencyIsMissing()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var archivePath = Path.Combine(root, "dependent-mod.zip");
            await File.WriteAllTextAsync(archivePath, "archive");
            var game = new Game { Name = "Fixture Game", InstallPath = root };
            var modId = Guid.NewGuid();
            var repository = new StubModRepository();
            var library = new StubModLibraryService
            {
                ImportResult = new ModImportResult
                {
                    ModId = modId,
                    Name = "Dependent mod",
                    ArchivePath = archivePath,
                    ArchiveSize = 7,
                    Format = "ZIP",
                    ModType = "Fixture",
                    Status = "NIEZAINSTALOWANY",
                    CopiedFiles = [],
                    BackupFiles = []
                },
                InstallResultFactory = mod => ImportResult(mod, "AKTYWNY")
            };
            viewModel = CreateViewModel(
                modRepository: repository,
                modLibraryService: library,
                modShieldResults: new CleanBagShieldResults(),
                modDependencyCheckService: new StubModDependencyCheckService
                {
                    Results = [DependencyRecord(game.Id, modId, ModDependencyCheckStatus.Missing)]
                });
            viewModel.SelectedGame = new GameCardViewModel(game);

            var imported = await viewModel.ImportModArchiveAsync(archivePath);

            Assert.True(imported);
            Assert.Equal(0, library.InstallCount);
            Assert.Equal("NIEZAINSTALOWANY", Assert.Single(repository.Mods).Status);
            Assert.Contains(viewModel.Notifications, notification =>
                notification.Title == "Zablokowano aktywację moda"
                && notification.Message.Contains("Fixture dependency is missing", StringComparison.Ordinal));
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchModImportActivatesAfterAllArchivesAreSaved()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var firstArchive = Path.Combine(root, "first.zip");
            var secondArchive = Path.Combine(root, "dependency.zip");
            await File.WriteAllTextAsync(firstArchive, "first archive");
            await File.WriteAllTextAsync(secondArchive, "dependency archive");
            var game = new Game { Name = "Fixture Game", InstallPath = root };
            var firstModId = Guid.NewGuid();
            var secondModId = Guid.NewGuid();
            var repository = new StubModRepository();
            var library = new StubModLibraryService
            {
                ImportResultFactory = path => new ModImportResult
                {
                    ModId = path == firstArchive ? firstModId : secondModId,
                    Name = path == firstArchive ? "First mod" : "Dependency mod",
                    ArchivePath = path,
                    ArchiveSize = 7,
                    Format = "ZIP",
                    ModType = "Fixture",
                    Status = "NIEZAINSTALOWANY",
                    CopiedFiles = [],
                    BackupFiles = []
                },
                InstallResultFactory = mod => ImportResult(mod, "AKTYWNY")
            };
            viewModel = CreateViewModel(
                modRepository: repository,
                modLibraryService: library,
                modShieldResults: new CleanBagShieldResults(),
                modDependencyCheckService: new StubModDependencyCheckService
                {
                    ResultsFactory = (checkedGame, mods) =>
                        mods.Any(mod => mod.Id == secondModId)
                            ? []
                            : [DependencyRecord(
                                checkedGame.Id,
                                firstModId,
                                ModDependencyCheckStatus.Missing)]
                },
                modConflictCheckService: new StubModConflictCheckService
                {
                    CurrentCheck = new ModConflictCheckRecord
                    {
                        GameId = game.Id,
                        Status = ModConflictCheckStatus.Clean,
                        CheckedAt = DateTimeOffset.UtcNow,
                        Snapshot = "clean"
                    }
                });
            viewModel.SelectedGame = new GameCardViewModel(game);
            viewModel.OpenAddModModalCommand.Execute(viewModel.SelectedGame);
            viewModel.QueueModArchive(firstArchive);
            viewModel.QueueModArchive(secondArchive);

            await viewModel.ConfirmModImportCommand.ExecuteAsync(null);

            Assert.Equal(2, library.ImportCount);
            Assert.Equal(2, library.InstallCount);
            Assert.All(repository.Mods, mod => Assert.Equal("AKTYWNY", mod.Status));
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OpeningModLibrarySchedulesConnectDetectionForExistingModsInBackground()
    {
        var root = CreateTemporaryDirectory();
        MainWindowViewModel? viewModel = null;
        try
        {
            var archivePath = Path.Combine(root, "existing-mod.zip");
            await File.WriteAllTextAsync(archivePath, "archive");
            var game = new Game { Name = "Fixture Game", InstallPath = root, EngineStatus = "GE" };
            var mods = new StubModRepository();
            var existingMod = new Mod
            {
                GameId = game.Id,
                Name = "Existing mod",
                Version = "1.0",
                ArchivePath = archivePath
            };
            await mods.UpsertAsync(existingMod);
            var connect = new RecordingConnectService(mods);
            var backgroundTasks = new QueuedBackgroundTaskRunner();
            viewModel = CreateViewModel(
                modRepository: mods,
                connectService: connect,
                backgroundTaskRunner: backgroundTasks);

            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(game));

            Assert.Equal(0, connect.FindMatchesCount);
            Assert.Single(backgroundTasks.Queued);
            await backgroundTasks.RunNextAsync();

            Assert.Equal(1, connect.FindMatchesCount);
            Assert.Equal(existingMod.Id, connect.LastInput!.ModId);
        }
        finally
        {
            viewModel?.StopModScanMonitor();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("AKTYWNY", true, false, false)]
    [InlineData("NIEZAINSTALOWANY", false, true, false)]
    [InlineData("WYŁĄCZONY", false, false, true)]
    [InlineData("BŁĄD", false, false, true)]
    public void BagModIconUsesActualModStatusNotBagSelection(
        string status, bool ready, bool download, bool repair)
    {
        var mod = new Mod { GameId = Guid.NewGuid(), Name = "Mod", Status = status };
        var selection = new BagModSelectionViewModel(mod, isActive: false);

        Assert.Equal(ready, selection.Icon.HasReadyIcon);
        Assert.Equal(download, selection.Icon.HasDownloadIcon);
        Assert.Equal(repair, selection.Icon.HasRepairIcon);

        selection.IsActive = true;
        Assert.Equal(ready, selection.Icon.HasReadyIcon);
        Assert.Equal(download, selection.Icon.HasDownloadIcon);
        Assert.Equal(repair, selection.Icon.HasRepairIcon);
    }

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
        var first = new GameCardViewModel(new Game
        {
            Name = "First", InstallPath = Path.GetTempPath(), EngineStatus = "GE"
        });
        var second = new GameCardViewModel(new Game
        {
            Name = "Second", InstallPath = Path.GetTempPath(), EngineStatus = "GE"
        });
        var empty = new GameCardViewModel(new Game
        {
            Name = "Empty", InstallPath = Path.GetTempPath(), EngineStatus = "GE"
        });
        var results = new StubModShieldResults(first.Id, second.Id);
        var viewModel = CreateViewModel(modRepository: new StubModRepository(), modShieldResults: results);

        Assert.Equal("BRAK DANYCH", viewModel.VirusScanProgressText);
        viewModel.SelectedGame = first;
        Assert.False(viewModel.HasVirusScanData);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(first);
        await results.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.OpenModLibraryCommand.ExecuteAsync(second);
        await WaitUntilAsync(() => viewModel.VirusScanProgressText == "50%", TimeSpan.FromSeconds(2));
        Assert.Equal(Color.Parse("#FF4F58"), Assert.IsType<SolidColorBrush>(viewModel.VirusScanRingBrush).Color);
        results.FirstResult.SetResult(new ModShieldSummary(1, 1, 0, 0, 0));
        await Task.Delay(50);
        Assert.Equal("50%", viewModel.VirusScanProgressText);

        await viewModel.OpenModLibraryCommand.ExecuteAsync(empty);
        await WaitUntilAsync(() => viewModel.VirusScanStatus == "BRAK DANYCH", TimeSpan.FromSeconds(2));
        Assert.False(viewModel.HasVirusScanData);
        Assert.Equal("BRAK DANYCH", viewModel.VirusScanProgressText);
        viewModel.CloseModLibraryCommand.Execute(null);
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
    public void ModCardIcon_UsesSuppliedImageOnlyForRepairStatuses()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "ModIconView.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var repairIcon = Assert.Single(view.Descendants(avalonia + "Border"),
            element => (string?)element.Attribute("IsVisible") == "{Binding HasRepairIcon}");
        Assert.Contains(repairIcon.Descendants(avalonia + "ImageBrush"),
            element => (string?)element.Attribute("Source") == "avares://Relay.App/Assets/mod-repair-icon.png");
        Assert.Contains(view.Descendants(avalonia + "Viewbox"),
            element => (string?)element.Attribute("IsVisible") == "{Binding HasReadyIcon}");
        Assert.Contains(view.Descendants(avalonia + "Viewbox"),
            element => (string?)element.Attribute("IsVisible") == "{Binding HasDownloadIcon}");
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
    public async Task CheckActiveLoadOrder_NotRequiredUsesCompactSuccessState()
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
        var mod = new Mod
        {
            GameId = game.Id,
            Name = "Single active mod",
            Status = "AKTYWNY"
        };
        repository.Mods.Add(mod);
        viewModel.Games.Add(game);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);
        orderService.Result = new ModLoadOrderRecord
        {
            GameId = game.Id,
            Engine = "GE",
            Status = ModLoadOrderStatus.NotRequired,
            PredictedModIds = [mod.Id],
            Snapshot = "snapshot",
            EvaluatedAt = DateTimeOffset.UtcNow
        };

        await viewModel.CheckActiveLoadOrderCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsLoadOrderModalOpen);
        Assert.Equal("Sortowanie niewymagane", viewModel.LoadOrderResultTitle);
        Assert.True(viewModel.IsLoadOrderNotRequired);
        Assert.False(viewModel.IsLoadOrderWarningVisible);
        Assert.Empty(viewModel.LoadOrderModalMods);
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
    public async Task DependencyNotification_MessageIncludesEveryBlockingRequirement()
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var first = DependencyRecord(gameId, modId, ModDependencyCheckStatus.Missing).Results[0] with
        {
            TargetIdentifier = "Package-One",
            RequiredVersion = "1.0.0"
        };
        var second = first with
        {
            TargetIdentifier = "Package-Two",
            RequiredVersion = "2.0.0",
            RawDeclaration = "Package-Two-2.0.0",
            Source = "second-manifest"
        };
        var notification = new DependencyNotification
        {
            Id = "multiple-requirements",
            GameId = gameId,
            ModId = modId,
            GameName = "Fixture Game",
            ModName = "Fixture Mod",
            Severity = DependencyNotificationSeverity.High,
            Result = first,
            Results = [first, second],
            IsActive = true,
            IsRead = false,
            FirstSeenAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var viewModel = CreateViewModel(
            dependencyNotifications: new StubDependencyNotificationService(notification));

        await viewModel.InitializeAsync();

        var item = Assert.Single(viewModel.Notifications);
        Assert.Contains("Package-One", item.Message);
        Assert.Contains("Package-Two", item.Message);
        Assert.Contains("1.0.0", item.Message);
        Assert.Contains("2.0.0", item.Message);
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
    public async Task InstallMod_PreparesLoaderImmediatelyThenRequiresExactFileReplacementConsent()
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
            PreparedResult = new ModLoaderInstallResult
            {
                IsInstalled = false,
                RequiresUserConfirmation = true,
                RequiresFileReplacementConfirmation = true,
                ExistingFiles = [existingFile],
                ErrorMessage = "Confirm replacement."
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
        Assert.True(viewModel.IsLoaderReplacementConfirmation);
        Assert.Equal(existingFile, viewModel.LoaderExistingFilesText);
        Assert.Equal(1, loaderService.InstallCalls);
        Assert.Empty(loaderService.ConfirmedExistingFiles[0]);
        Assert.False(loaderService.InstallationConfirmations[0]);

        loaderService.BlockUntilCancelled = true;
        loaderService.InstallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var installTask = viewModel.ConfirmLoaderInstallCommand.ExecuteAsync(null);
        await loaderService.InstallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(existingFile, Assert.Single(loaderService.ConfirmedExistingFiles[1]));
        Assert.True(loaderService.InstallationConfirmations[1]);
        Assert.True(viewModel.IsLoaderInstallationInProgress);

        viewModel.CancelLoaderInstallCommand.Execute(null);
        await installTask;

        Assert.False(viewModel.IsLoaderInstallationInProgress);
        Assert.Equal("Operacja anulowana", viewModel.LoaderConfirmationTitle);
        Assert.True(viewModel.IsLoaderConfirmationOpen);
    }

    [Fact]
    public async Task InstallMod_PreparesLoaderBeforeAskingConsentEvenWithoutReplacementFiles()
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
            PreparedResult = new ModLoaderInstallResult
            {
                IsInstalled = false,
                RequiresUserConfirmation = true,
                RequiresFileReplacementConfirmation = false,
                ErrorMessage = "Prepared and scanned."
            },
            InstallResult = new ModLoaderInstallResult
            {
                IsInstalled = false,
                RequiresFileReplacementConfirmation = false,
                ErrorMessage = "Not installed."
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
        Assert.False(viewModel.IsLoaderReplacementConfirmation);
        Assert.Equal("Zainstaluj loader", viewModel.LoaderConfirmationActionText);
        Assert.Equal(1, loaderService.InstallCalls);
        Assert.False(loaderService.InstallationConfirmations[0]);
        Assert.False(viewModel.IsLoaderInstallationInProgress);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupRecoveryBlocksFileOperationsUntilRecoveryIsVerified(bool rollbackCompleted)
    {
        var repository = new StubModRepository();
        var gameId = Guid.NewGuid();
        var mod = new Mod
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            Name = "Startup recovery fixture",
            ArchivePath = Path.Combine(Path.GetTempPath(), "startup-recovery.zip")
        };
        await repository.UpsertAsync(mod);

        var recovery = new TaskCompletionSource<IReadOnlyList<ModInstallRecoveryResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var library = new StubModLibraryService
        {
            RecoveryTask = recovery.Task,
            RecoveryStarted = recoveryStarted
        };
        var viewModel = CreateViewModel(
            modRepository: repository,
            modLibraryService: library);
        var game = new GameCardViewModel(new Game
        {
            Id = gameId,
            Name = "Startup recovery fixture",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "UN"
        });
        viewModel.Games.Add(game);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(game);

        var initialization = viewModel.InitializeAsync();
        await recoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(viewModel.IsStartupRecoveryComplete);
        await viewModel.InstallModCommand.ExecuteAsync(Assert.Single(viewModel.ModLibraryItems));
        Assert.Equal(0, library.InstallCount);
        Assert.Contains(
            viewModel.Notifications,
            notification => notification.OperationReason?.Contains(
                "odzyskiwania operacji startowych",
                StringComparison.OrdinalIgnoreCase) == true);

        recovery.SetResult(rollbackCompleted
            ? []
            : [
                new ModInstallRecoveryResult
                {
                    TransactionId = Guid.NewGuid(),
                    GameId = gameId,
                    ModName = mod.Name,
                    RollbackCompleted = false,
                    Description = "Fixture rollback failure."
                }
            ]);
        await initialization.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(rollbackCompleted, viewModel.IsStartupRecoveryComplete);
    }

    [Fact]
    public async Task StartupSafeScanRecoveryFailureKeepsFileOperationsBlocked()
    {
        var gameRepository = new StubGameRepository();
        var game = new Game
        {
            Name = "Synthetic unresolved recovery",
            InstallPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            EngineStatus = "GE"
        };
        await gameRepository.UpsertAsync(game);
        var repository = new StubModRepository();
        await repository.UpsertAsync(new Mod
        {
            GameId = game.Id,
            Name = "Synthetic mod",
            Status = "WYŁĄCZONY"
        });
        var library = new StubModLibraryService();
        var safeScan = new FailingSafeScanService();
        var viewModel = CreateViewModel(
            repository: gameRepository,
            modRepository: repository,
            modLibraryService: library,
            safeScan: safeScan);

        await viewModel.InitializeAsync();
        await viewModel.OpenModLibraryCommand.ExecuteAsync(viewModel.Games.Single());
        await viewModel.InstallModCommand.ExecuteAsync(Assert.Single(viewModel.ModLibraryItems));

        Assert.False(viewModel.IsStartupRecoveryComplete);
        Assert.True(viewModel.HasStartupRecoveryStatus);
        Assert.Contains("wymaga uwagi", viewModel.StartupRecoveryStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, library.InstallCount);
        Assert.Equal(0, library.RecoveryCount);
        Assert.Contains(
            viewModel.Notifications,
            notification => notification.VerificationCode == "SafeScanRecovery");
    }

    [Fact]
    public async Task StartupSafeScanRecoveryShowsProgressBlocksWritesAndRefreshesOpenModCards()
    {
        var gameRepository = new StubGameRepository();
        var game = new Game
        {
            Name = "Synthetic recovery game",
            InstallPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            EngineStatus = "GE"
        };
        await gameRepository.UpsertAsync(game);
        var repository = new StubModRepository();
        var mod = new Mod
        {
            GameId = game.Id,
            Name = "Synthetic mod",
            Status = "WYŁĄCZONY"
        };
        await repository.UpsertAsync(mod);

        var library = new StubModLibraryService();
        var safeScan = new DeferredSafeScanService();
        var viewModel = CreateViewModel(
            repository: gameRepository,
            modRepository: repository,
            modLibraryService: library,
            safeScan: safeScan);
        var initialization = viewModel.InitializeAsync();
        try
        {
            await safeScan.RecoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(viewModel.IsStartupRecoveryComplete);
            Assert.True(viewModel.HasStartupRecoveryStatus);
            Assert.Contains("Sprawdzanie odzyskiwania", viewModel.StartupRecoveryStatus);

            await viewModel.OpenModLibraryCommand.ExecuteAsync(viewModel.Games.Single());
            var modCard = Assert.Single(viewModel.ModLibraryItems);
            await viewModel.InstallModCommand.ExecuteAsync(modCard);
            Assert.Equal(0, library.InstallCount);

            await repository.UpsertAsync(mod with { Status = "AKTYWNY" });
            safeScan.CompleteRecovery();
            await initialization.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(viewModel.IsStartupRecoveryComplete);
            Assert.False(viewModel.HasStartupRecoveryStatus);
            Assert.Equal("AKTYWNY", modCard.Status);
        }
        finally
        {
            safeScan.CompleteRecovery();
            viewModel.StopModScanMonitor();
        }
    }

    [Fact]
    public async Task InstallMod_DoesNotOpenConfirmationWhileLoaderIsBeingPrepared()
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
            PreparedResult = new ModLoaderInstallResult
            {
                IsInstalled = false,
                RequiresUserConfirmation = true,
                RequiresFileReplacementConfirmation = false
            },
            InstallResult = new ModLoaderInstallResult
            {
                IsInstalled = false,
                RequiresFileReplacementConfirmation = false
            },
            BlockUntilCancelled = true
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

        var preparationTask = viewModel.InstallModCommand.ExecuteAsync(modCard);
        await loaderService.InstallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsLoaderPreparing);
        Assert.False(viewModel.IsLoaderConfirmationOpen);
        Assert.False(Assert.Single(loaderService.InstallationConfirmations));
        viewModel.CancelLoaderInstallCommand.Execute(null);
        await preparationTask;

        Assert.False(viewModel.IsLoaderPreparing);
        Assert.False(viewModel.IsLoaderInstallationInProgress);
        Assert.False(viewModel.IsLoaderConfirmationOpen);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteSelectedMod_PreservesRecordWhenArchiveCannotBeStaged(bool archiveExists)
    {
        var archivePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
        if (archiveExists)
            await File.WriteAllTextAsync(archivePath, "archive");
        try
        {
            var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
            var target = new Mod
            {
                GameId = game.Id,
                Name = "Shared library",
                Status = "NIEZAINSTALOWANY",
                ArchivePath = archivePath
            };
            var repository = new StubModRepository();
            repository.Mods.Add(target);
            var games = new StubGameRepository();
            await games.UpsertAsync(game);
            var warehouse = new StubModWarehouseService { ReturnNullOnStage = true };
            var library = new StubModLibraryService { DisableResult = ImportResult(target, "WYŁĄCZONY") };
            var viewModel = CreateViewModel(
                repository: games,
                modRepository: repository,
                modWarehouse: warehouse,
                modLibraryService: library,
                modDependencyGraphService: new StubModDependencyGraphService());
            viewModel.SelectedGame = new GameCardViewModel(game);
            viewModel.SelectedModCard = new ModCardViewModel(target);

            await viewModel.DeleteSelectedModCommand.ExecuteAsync(null);

            Assert.Contains(repository.Mods, mod => mod.Id == target.Id);
            Assert.Equal(archiveExists, File.Exists(archivePath));
            Assert.Equal(target.Id, Assert.Single(warehouse.StagedModIds));
            Assert.Equal(0, warehouse.CommitCount);
            Assert.Contains(viewModel.Notifications, item =>
                item.Title == "Cofnięto operację z powodu błędu"
                && item.Message.Contains("archiwum moda", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task DeleteSelectedMod_RestoresStagedFolderWhenRecordedArchiveIsOutsideIt()
    {
        var archivePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
        await File.WriteAllTextAsync(archivePath, "archive");
        try
        {
            var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
            var target = new Mod
            {
                GameId = game.Id,
                Name = "Shared library",
                Status = "NIEZAINSTALOWANY",
                ArchivePath = archivePath
            };
            var repository = new StubModRepository();
            repository.Mods.Add(target);
            var games = new StubGameRepository();
            await games.UpsertAsync(game);
            var warehouse = new StubModWarehouseService();
            var library = new StubModLibraryService { DisableResult = ImportResult(target, "WYŁĄCZONY") };
            var viewModel = CreateViewModel(
                repository: games,
                modRepository: repository,
                modWarehouse: warehouse,
                modLibraryService: library,
                modDependencyGraphService: new StubModDependencyGraphService());
            viewModel.SelectedGame = new GameCardViewModel(game);
            viewModel.SelectedModCard = new ModCardViewModel(target);

            await viewModel.DeleteSelectedModCommand.ExecuteAsync(null);

            Assert.Contains(repository.Mods, mod => mod.Id == target.Id);
            Assert.True(File.Exists(archivePath));
            Assert.Equal(target.Id, Assert.Single(warehouse.StagedModIds));
            Assert.Equal(1, warehouse.RestoreCount);
            Assert.Equal(0, warehouse.CommitCount);
            Assert.Contains(viewModel.Notifications, item =>
                item.Title == "Cofnięto operację z powodu błędu"
                && item.Message.Contains("zabezpieczonym katalogu", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task DeleteSelectedMod_DeletesWhenRecordedArchiveIsInStagedFolder()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var target = new Mod { GameId = game.Id, Name = "Shared library", Status = "NIEZAINSTALOWANY" };
        var warehouse = new StubModWarehouseService();
        target = target with
        {
            ArchivePath = Path.Combine(warehouse.EnsureModFolder(game, target), "source", "archive.zip")
        };
        var repository = new StubModRepository();
        repository.Mods.Add(target);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var library = new StubModLibraryService { DisableResult = ImportResult(target, "WYŁĄCZONY") };
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modWarehouse: warehouse,
            modLibraryService: library,
            modDependencyGraphService: new StubModDependencyGraphService());
        viewModel.SelectedGame = new GameCardViewModel(game);
        viewModel.SelectedModCard = new ModCardViewModel(target);

        await viewModel.DeleteSelectedModCommand.ExecuteAsync(null);

        Assert.DoesNotContain(repository.Mods, mod => mod.Id == target.Id);
        Assert.Equal(target.Id, Assert.Single(warehouse.StagedModIds));
        Assert.Equal(1, warehouse.CommitCount);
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
    public async Task InstallMod_PreemptsBackgroundAndReleasesGateWhileBlockedDependencyLookupRuns()
    {
        var game = new Game { Name = "Dependency Game", InstallPath = Path.GetTempPath() };
        var mod = new Mod { GameId = game.Id, Name = "Candidate mod" };
        var repository = new StubModRepository();
        repository.Mods.Add(mod);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var record = DependencyRecord(game.Id, mod.Id, ModDependencyCheckStatus.Missing);
        var check = new StubModDependencyCheckService { Results = [record] };
        var service = new StubDependencyNotificationService(new DependencyNotification
        {
            Id = "pending", GameId = game.Id, ModId = mod.Id, GameName = game.Name, ModName = mod.Name,
            Result = record.Results[0], Results = record.Results, Severity = DependencyNotificationSeverity.High,
            IsActive = true, IsRead = false, IsSearchingDependencies = true,
            FirstSeenAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        }) { EnrichmentRelease = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var runner = new QueuedBackgroundTaskRunner();
        var operations = new Relay.Infrastructure.Storage.GameOperationState();
        Assert.True(operations.TryBeginVerification(game.Id, default, out var verification));
        using var background = verification!;
        var library = new StubModLibraryService();
        var viewModel = CreateViewModel(
            repository: games, modRepository: repository, modLibraryService: library,
            modDependencyCheckService: check, dependencyNotifications: service,
            backgroundTaskRunner: runner, gameOperations: operations);
        viewModel.SelectedGame = new GameCardViewModel(game);

        await viewModel.InstallModCommand.ExecuteAsync(new ModCardViewModel(mod)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(background.CancellationToken.IsCancellationRequested);
        Assert.False(operations.IsOperationInProgress(game.Id));
        Assert.Equal(0, library.InstallCount);
        var lookup = runner.RunNextAsync();
        await service.EnrichmentStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(operations.TryBeginOperation(game.Id, out var nextCheck));
        nextCheck!.Dispose();
        service.EnrichmentRelease.SetResult();
        await lookup.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(operations.IsOperationInProgress(game.Id));
        Assert.DoesNotContain(viewModel.Notifications, notification => notification.Title == "Operacja wstrzymana");
        viewModel.StopBackgroundVerification();
    }

    [Fact]
    public async Task ApplyConflictResolution_WhenGameIsBusy_ShowsReasonAndKeepsDialogOpen()
    {
        var game = new Game { Name = "Conflict Game", InstallPath = Path.GetTempPath() };
        var keep = new Mod { GameId = game.Id, Name = "Keep mod", Status = "AKTYWNY" };
        var disable = new Mod { GameId = game.Id, Name = "Disable mod", Status = "AKTYWNY" };
        var repository = new StubModRepository();
        repository.Mods.AddRange([keep, disable]);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var conflict = new ModConflictCheckFinding
        {
            EdgeId = Guid.NewGuid(),
            ModIds = [keep.Id, disable.Id],
            State = ModConflictState.DeclaredConflict,
            Reason = "Fixture conflict",
            Severity = ModConflictSeverity.Medium,
            Confidence = ModConflictConfidence.High,
            Source = "Fixture",
            Scope = ModConflictScope.Current,
            IsActiveConflict = true
        };
        var notification = new RelayNotification(
            "Konflikt modów",
            "Fixture conflict",
            DateTimeOffset.UtcNow,
            keep.Name)
        {
            Conflict = conflict,
            VerificationGameId = game.Id
        };
        var operations = new Relay.Infrastructure.Storage.GameOperationState();
        using var busyOperation = operations.BeginOperation(game.Id);
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modConflictCheckService: new StubModConflictCheckService(),
            gameOperations: operations);
        var propertyChanges = new List<string?>();
        viewModel.PropertyChanged += (_, args) => propertyChanges.Add(args.PropertyName);

        await viewModel.SelectNotificationCommand.ExecuteAsync(notification);
        viewModel.SetNotificationsOpen(false);

        Assert.False(viewModel.IsNotificationsOpen);
        Assert.NotNull(viewModel.SelectedNotification);
        await viewModel.ApplyConflictResolutionCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsConflictResolutionModalOpen);
        Assert.Contains(nameof(viewModel.IsConflictResolutionModalOpen), propertyChanges);
        Assert.False(viewModel.IsNotificationsOpen);
        Assert.Contains("inna operacja", viewModel.ConflictResolutionStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(operations.IsOperationInProgress(game.Id));
    }

    [Fact]
    public async Task ApplyConflictResolution_WhenOperationGateIsUnavailable_FailsClosed()
    {
        var game = new Game { Name = "Conflict Game", InstallPath = Path.GetTempPath() };
        var keep = new Mod { GameId = game.Id, Name = "Keep mod", Status = "AKTYWNY" };
        var disable = new Mod { GameId = game.Id, Name = "Disable mod", Status = "AKTYWNY" };
        var repository = new StubModRepository();
        repository.Mods.AddRange([keep, disable]);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var conflict = new ModConflictCheckFinding
        {
            EdgeId = Guid.NewGuid(),
            ModIds = [keep.Id, disable.Id],
            State = ModConflictState.DeclaredConflict,
            Reason = "Fixture conflict",
            Severity = ModConflictSeverity.Medium,
            Confidence = ModConflictConfidence.High,
            Source = "Fixture",
            Scope = ModConflictScope.Current,
            IsActiveConflict = true
        };
        var notification = new RelayNotification(
            "Konflikt modów",
            "Fixture conflict",
            DateTimeOffset.UtcNow,
            keep.Name)
        {
            Conflict = conflict,
            VerificationGameId = game.Id
        };
        var conflictService = new StubModConflictCheckService();
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modConflictCheckService: conflictService);

        await viewModel.SelectNotificationCommand.ExecuteAsync(notification);
        await viewModel.ApplyConflictResolutionCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsConflictResolutionModalOpen);
        Assert.Contains("bramka operacji", viewModel.ConflictResolutionStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(conflictService.AppliedPlan);
        Assert.Equal("AKTYWNY", Assert.Single(repository.Mods, mod => mod.Id == disable.Id).Status);
    }

    [Fact]
    public async Task ApplyConflictResolution_UsesOnlyOtherActiveMembersOfCurrentConfirmedFinding()
    {
        var game = new Game { Name = "Conflict Game", InstallPath = Path.GetTempPath() };
        var keep = new Mod { GameId = game.Id, Name = "Keep mod", Status = "AKTYWNY" };
        var disable = new Mod { GameId = game.Id, Name = "Disable mod", Status = "AKTYWNY" };
        var inactive = new Mod { GameId = game.Id, Name = "Inactive mod", Status = "WYŁĄCZONY" };
        var repository = new StubModRepository();
        repository.Mods.AddRange([keep, disable, inactive]);
        var games = new StubGameRepository();
        await games.UpsertAsync(game);
        var conflict = new ModConflictCheckFinding
        {
            EdgeId = Guid.NewGuid(),
            ModIds = [keep.Id, disable.Id, inactive.Id],
            State = ModConflictState.DeclaredConflict,
            Reason = "Fixture conflict",
            Severity = ModConflictSeverity.Medium,
            Confidence = ModConflictConfidence.High,
            Source = "Fixture",
            Scope = ModConflictScope.Mixed,
            IsActiveConflict = true
        };
        var notification = new RelayNotification(
            "Konflikt modów",
            "Fixture conflict",
            DateTimeOffset.UtcNow,
            keep.Name)
        {
            Conflict = conflict,
            VerificationGameId = game.Id
        };
        var check = new StubModConflictCheckService
        {
            ApplyCallback = _ => repository.UpsertAsync(disable with { Status = "WYŁĄCZONY" }),
            CurrentCheck = new ModConflictCheckRecord
            {
                GameId = game.Id,
                Status = ModConflictCheckStatus.Confirmed,
                Findings = [conflict],
                CheckedAt = DateTimeOffset.UtcNow,
                Snapshot = "current"
            }
        };
        var dependencyCheck = new StubModDependencyCheckService();
        var viewModel = CreateViewModel(
            repository: games,
            modRepository: repository,
            modLibraryService: new StubModLibraryService(),
            modDependencyCheckService: dependencyCheck,
            modConflictCheckService: check,
            gameOperations: new Relay.Infrastructure.Storage.GameOperationState());

        await viewModel.SelectNotificationCommand.ExecuteAsync(notification);
        await viewModel.ApplyConflictResolutionCommand.ExecuteAsync(null);

        Assert.NotNull(check.AppliedPlan);
        Assert.Equal(keep.Id, check.AppliedPlan.KeepModId);
        Assert.Equal([disable.Id], check.AppliedPlan.DisableModIds);
        Assert.Equal("WYŁĄCZONY", Assert.Single(
            dependencyCheck.CheckedMods, mod => mod.Id == disable.Id).Status);
        Assert.False(viewModel.IsConflictResolutionModalOpen);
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
    public void EngineIdleDescriptionIdentifiesDoubleClickAsDemonstration()
    {
        var viewModel = CreateViewModel();

        Assert.Equal(RelayEngineState.Idle, viewModel.EngineState);
        Assert.Contains("Dwukrotne kliknięcie uruchamia demonstrację", viewModel.EngineDescription);
    }

    [Fact]
    public async Task ClosingModLibraryCancelsInFlightRunningGameCheck()
    {
        var detector = new BlockingRunningGameDetector();
        var viewModel = CreateViewModel(runningGameDetector: detector);
        await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(new Game
        {
            Id = Guid.NewGuid(),
            Name = "Fixture",
            InstallPath = Path.GetTempPath(),
            EngineStatus = "GE"
        }));
        var token = await detector.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        try
        {
            viewModel.CloseModLibraryCommand.Execute(null);
            Assert.True(token.IsCancellationRequested);
            await detector.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            detector.Release();
            viewModel.StopRunningGameMonitor();
        }
    }

    [Fact]
    public async Task ShieldFileWatcherTracksVisibleEnginePanelAcrossLibraryNavigation()
    {
        var root = CreateTemporaryDirectory();
        var warehouse = new ModWarehouseService(new AppDataPaths(root));
        var viewModel = CreateViewModel(
            modRepository: new StubModRepository(),
            modWarehouse: warehouse,
            modShieldResults: new CleanBagShieldResults());
        var watcherField = typeof(MainWindowViewModel).GetField(
            "_modScanWatcher",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        try
        {
            await viewModel.OpenModLibraryCommand.ExecuteAsync(new GameCardViewModel(new Game
            {
                Id = Guid.NewGuid(),
                Name = "Fixture",
                InstallPath = Path.GetTempPath(),
                EngineStatus = "GE"
            }));

            Assert.NotNull(watcherField.GetValue(viewModel));
            viewModel.CloseModLibraryCommand.Execute(null);
            Assert.NotNull(watcherField.GetValue(viewModel));

            viewModel.NavigateToSettingsCommand.Execute(null);
            Assert.Null(watcherField.GetValue(viewModel));
        }
        finally
        {
            viewModel.CloseModLibraryCommand.Execute(null);
            viewModel.StopModScanMonitor();
            Directory.Delete(root, recursive: true);
        }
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
    public void NotificationsPopup_HidesReadItemsOnNextOpenButRetainsFindings()
    {
        var viewModel = CreateViewModel();
        var first = new RelayNotification("First", "Details", DateTimeOffset.UtcNow);
        var second = new RelayNotification("Second", "Details", DateTimeOffset.UtcNow);
        viewModel.Notifications.Add(first);
        viewModel.Notifications.Add(second);

        viewModel.SetNotificationsOpen(true);
        viewModel.SelectNotificationCommand.Execute(first);
        Assert.Equal(2, viewModel.NotificationsForPopup.Count);
        viewModel.SetNotificationsOpen(false);

        viewModel.SetNotificationsOpen(true);

        Assert.Same(second, Assert.Single(viewModel.NotificationsForPopup));
        Assert.Equal(2, viewModel.Notifications.Count);
        var retained = Assert.Single(viewModel.Notifications,
            notification => notification.NotificationId == first.NotificationId);
        Assert.True(retained.IsRead);
    }

    [Fact]
    public async Task ClearAllNotifications_ClearsPopupAndBadgeWithoutResolvingSavedFindings()
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var dependency = new DependencyNotification
        {
            Id = "clear-dependency", GameId = gameId, ModId = modId,
            GameName = "Game", ModName = "Mod", Severity = DependencyNotificationSeverity.High,
            Result = DependencyRecord(gameId, modId, ModDependencyCheckStatus.Missing).Results[0],
            IsActive = true, IsRead = false,
            FirstSeenAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        var service = new StubDependencyNotificationService(dependency);
        var viewModel = CreateViewModel(dependencyNotifications: service);
        await viewModel.InitializeAsync();
        viewModel.SetNotificationsOpen(true);
        viewModel.Notifications.Add(new RelayNotification("Local", "Details", DateTimeOffset.UtcNow));

        await viewModel.ClearAllNotificationsCommand.ExecuteAsync(null);

        Assert.Empty(viewModel.NotificationsForPopup);
        Assert.Equal(0, viewModel.UnreadNotificationCount);
        Assert.All(viewModel.Notifications, notification => Assert.True(notification.IsRead));
        var saved = Assert.Single(await service.GetAllAsync());
        Assert.True(saved.IsRead);
        Assert.True(saved.IsActive);
        Assert.Equal(ModDependencyCheckStatus.Missing, saved.Result!.Status);

        var reopened = CreateViewModel(dependencyNotifications: service);
        await reopened.InitializeAsync();
        reopened.SetNotificationsOpen(true);
        Assert.Empty(reopened.NotificationsForPopup);
        Assert.True(Assert.Single(reopened.Notifications).Dependency!.IsActive);
    }

    [Fact]
    public async Task ClearAllNotifications_FailedAcknowledgementRemainsVisibleAndReportsFailure()
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var dependency = new DependencyNotification
        {
            Id = "changed", GameId = gameId, ModId = modId,
            GameName = "Game", ModName = "Mod", Severity = DependencyNotificationSeverity.High,
            Result = DependencyRecord(gameId, modId, ModDependencyCheckStatus.Missing).Results[0],
            IsActive = true, IsRead = false,
            FirstSeenAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        var service = new StubDependencyNotificationService(dependency) { RejectAcknowledgement = true };
        var viewModel = CreateViewModel(dependencyNotifications: service);
        await viewModel.InitializeAsync();
        viewModel.SetNotificationsOpen(true);

        await viewModel.ClearAllNotificationsCommand.ExecuteAsync(null);

        Assert.Contains(viewModel.NotificationsForPopup, notification => notification.Dependency?.Id == dependency.Id);
        Assert.Contains(viewModel.NotificationsForPopup,
            notification => notification.Title == "Nie udało się usunąć wszystkich powiadomień");
        Assert.False((await service.GetAllAsync())[0].IsRead);
    }

    [Fact]
    public async Task ClearAllNotifications_NewUnreadVersionOfFindingIsVisible()
    {
        var viewModel = CreateViewModel();
        var notification = new RelayNotification("First", "Details", DateTimeOffset.UtcNow);
        viewModel.Notifications.Add(notification);
        viewModel.SetNotificationsOpen(true);
        await viewModel.ClearAllNotificationsCommand.ExecuteAsync(null);
        Assert.Empty(viewModel.NotificationsForPopup);

        viewModel.Notifications[0] = notification with { Message = "New details", IsRead = false };

        Assert.Single(viewModel.NotificationsForPopup);
        Assert.Equal(1, viewModel.UnreadNotificationCount);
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
    public void UpdateNotificationDetailsUseWideCardAndDoNothingKeepsTheFinding()
    {
        var viewModel = CreateViewModel();
        var update = new ModUpdateNotification
        {
            Id = "update-1",
            GameId = Guid.NewGuid(),
            ModId = Guid.NewGuid(),
            GameName = "Test game",
            ModName = "Better Combat",
            Platform = ConnectPlatform.NexusMods,
            SourceSignature = "source",
            InstalledVersion = "1.2.0",
            AvailableVersion = "1.4.0",
            Status = ModUpdateStatus.UpdateAvailable
        };
        var notification = new RelayNotification(
            "Dostępna aktualizacja moda",
            "Better Combat",
            DateTimeOffset.UtcNow)
        {
            Update = update
        };
        viewModel.Notifications.Add(notification);

        viewModel.SelectedNotification = notification;

        Assert.True(viewModel.IsAvailableUpdateSelected);
        Assert.Equal(540, viewModel.NotificationPopupWidth);
        Assert.Equal("Nexus Mods", notification.UpdatePlatformDisplay);
        Assert.Equal("NEXUS MODS", notification.UpdatePlatformLabel);
        Assert.Equal("1.2.0", notification.UpdateInstalledVersionDisplay);
        Assert.Equal("1.4.0", notification.UpdateAvailableVersionDisplay);
        Assert.Equal("Data wydania nieznana", notification.UpdateDateDisplay);
        Assert.Equal(
            "CONNECT nie udostępnił historii zmian dla tego wydania.",
            notification.UpdateChangelogDisplay);

        var incompatible = notification with
        {
            Update = update with { LoaderCompatibility = ModUpdateCompatibility.Incompatible }
        };
        viewModel.SelectedNotification = incompatible;
        Assert.Equal("Niezgodna wersja moda", incompatible.DisplayTitle);
        Assert.True(viewModel.IsSelectedUpdateIncompatible);
        Assert.Equal("NIEZGODNA WERSJA", viewModel.UpdateApplyButtonText);
        viewModel.SelectedNotification = notification;

        viewModel.BackToNotificationsCommand.Execute(null);

        Assert.Null(viewModel.SelectedNotification);
        Assert.Equal(540, viewModel.NotificationPopupWidth);
        Assert.Single(viewModel.Notifications);
    }

    [Fact]
    public void ManualUpdateReplacementRequiresTheSameConfirmedIdentityAndEngine()
    {
        var gameId = Guid.NewGuid();
        var identityMethod = typeof(MainWindowViewModel).GetMethod(
            "HasSameConfirmedModIdentity",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var existing = CreateIdentity(gameId, "official-package-id", "Unity");

        Assert.True((bool)identityMethod.Invoke(
            null,
            [existing, CreateIdentity(gameId, "official-package-id", "Unity")])!);
        Assert.False((bool)identityMethod.Invoke(
            null,
            [existing, CreateIdentity(gameId, "different-id", "Unity")])!);
        Assert.False((bool)identityMethod.Invoke(
            null,
            [existing, CreateIdentity(gameId, "official-package-id", "Unreal")])!);
        Assert.False((bool)identityMethod.Invoke(
            null,
            [existing, CreateIdentity(gameId, "official-package-id", "Unity", ModIdentityConfidence.Inferred)])!);

        static ModIdentity CreateIdentity(
            Guid id,
            string originalId,
            string engine,
            ModIdentityConfidence confidence = ModIdentityConfidence.Confirmed) =>
            new()
            {
                RelayModId = Guid.NewGuid(),
                GameId = id,
                OriginalId = originalId,
                Version = "2.0.0",
                Engine = engine,
                ContentSha256 = new string('A', 64),
                ArchiveSha256 = new string('B', 64),
                WorkContentSignature = new string('C', 64),
                AnalyzedArchiveSize = 1,
                AnalyzedArchiveLastWriteUtc = DateTimeOffset.UtcNow,
                Confidence = confidence
            };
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
    public async Task ConfirmModImportFailureShowsFriendlyNotificationAndKeepsTechnicalDetailsInDiagnostics()
    {
        var failure = new IOException("SQLite error at C:\\private\\relay.db");
        var errorHandler = new StubErrorHandler();
        var modLibrary = new StubModLibraryService
        {
            ImportGate = new TaskCompletionSource<ModImportResult>(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var viewModel = CreateViewModel(
            errorHandler: errorHandler,
            modLibraryService: modLibrary,
            modRepository: new StubModRepository());
        var game = new Game
        {
            Id = Guid.NewGuid(),
            Name = "Fixture",
            InstallPath = Path.GetTempPath()
        };

        viewModel.OpenAddModModalCommand.Execute(new GameCardViewModel(game));
        viewModel.QueueModArchive("C:\\RelayTests\\broken.zip");
        var confirmTask = viewModel.ConfirmModImportCommand.ExecuteAsync(null);
        modLibrary.ImportGate.SetException(failure);
        await confirmTask;

        var notification = Assert.Single(viewModel.Notifications);
        Assert.Equal("Nie udało się dodać moda", notification.Title);
        Assert.Contains("DIAGNOSTICS", notification.Message);
        Assert.DoesNotContain("SQLite error", notification.Message);
        Assert.DoesNotContain("private", notification.Message);
        Assert.Contains("DIAGNOSTICS", viewModel.DropPreviewMessage);
        Assert.Same(failure, Assert.Single(errorHandler.Exceptions));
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

    [Fact]
    public async Task DependencyPageCommandRejectsUrlForDifferentMod()
    {
        var errors = new StubErrorHandler();
        var viewModel = CreateViewModel(errorHandler: errors);
        var match = new SmartDependencyMatch
        {
            Name = "Example",
            Platform = ConnectPlatform.NexusMods,
            PlatformGameId = "skyrim",
            PlatformModId = "123",
            OfficialPageUrl = "https://www.nexusmods.com/skyrim/mods/456",
            RecognitionStatus = SmartDependencyRecognitionStatus.Confirmed
        };

        await viewModel.OpenSmartDependencyPageCommand.ExecuteAsync(match);

        Assert.Single(errors.Exceptions);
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
        IModLoadOrderService? modLoadOrderService = null,
        IBagService? bagService = null,
        IConnectService? connectService = null,
        IBackgroundTaskRunner? backgroundTaskRunner = null,
        IModConflictCheckService? modConflictCheckService = null,
        IGameOperationState? gameOperations = null,
        ISafeScanService? safeScan = null,
        IRunningGameDetector? runningGameDetector = null)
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
            safeScan: safeScan,
            modShieldResults: modShieldResults,
            gameBackups: gameBackups,
            modLoaderService: modLoaderService,
            modDependencyCheckService: modDependencyCheckService ?? new StubModDependencyCheckService(),
            dependencyNotifications: dependencyNotifications,
            modDependencyGraphService: modDependencyGraphService ?? new StubModDependencyGraphService(),
            modLoadOrderService: modLoadOrderService,
            modConflictCheckService: modConflictCheckService,
            bagService: bagService,
            connectService: connectService,
            backgroundTaskRunner: backgroundTaskRunner,
            gameOperations: gameOperations,
            runningGameDetector: runningGameDetector);
    }

    private sealed class BlockingRunningGameDetector : IRunningGameDetector
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(cancellationToken);
            try
            {
                await Task.WhenAny(_release.Task, Task.Delay(Timeout.Infinite, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
            finally
            {
                Finished.TrySetResult();
            }
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class FailingSafeScanService : ISafeScanService
    {
        public event EventHandler<SafeScanProgress>? ProgressChanged
        {
            add { }
            remove { }
        }

        public Task<SafeScanResult> ScanAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> HasPendingRecoveryAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task RecoverInterruptedSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("Safe Scan recovery is unresolved."));
    }

    private sealed class DeferredSafeScanService : ISafeScanService
    {
        private readonly TaskCompletionSource<bool> _recovery =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<SafeScanProgress>? ProgressChanged
        {
            add { }
            remove { }
        }

        public TaskCompletionSource<bool> RecoveryStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SafeScanResult> ScanAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> HasPendingRecoveryAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task RecoverInterruptedSessionsAsync(CancellationToken cancellationToken = default)
        {
            RecoveryStarted.TrySetResult(true);
            return _recovery.Task.WaitAsync(cancellationToken);
        }

        public void CompleteRecovery() => _recovery.TrySetResult(true);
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
        public Func<Game, IReadOnlyList<Mod>, IReadOnlyList<ModDependencyCheckRecord>>? ResultsFactory { get; set; }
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
            return Task.FromResult(ResultsFactory?.Invoke(game, mods) ?? Results);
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

        public Task<ModDependencyGraph> GetGraphForPlannedModsAsync(
            Guid gameId,
            IReadOnlyList<Mod> plannedMods,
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
        public bool RejectAcknowledgement { get; init; }
        public TaskCompletionSource EnrichmentStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? EnrichmentRelease { get; init; }

        public Task<IReadOnlyList<DependencyNotification>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DependencyNotification>>([_notification]);

        public Task<IReadOnlyList<DependencyNotification>> SynchronizeAsync(
            Game game, IReadOnlyList<Mod> mods, IReadOnlyList<ModDependencyCheckRecord> records,
            CancellationToken cancellationToken = default, Guid? activationModId = null,
            bool beginLookup = false) => GetAllAsync(cancellationToken);

        public async Task<IReadOnlyList<DependencyNotification>> EnrichAsync(
            Game game, IReadOnlyList<Mod> mods, IReadOnlyList<ModDependencyCheckRecord> records,
            CancellationToken cancellationToken = default, Guid? activationModId = null)
        {
            EnrichmentStarted.TrySetResult();
            if (EnrichmentRelease is not null)
                await EnrichmentRelease.Task.WaitAsync(cancellationToken);
            _notification = _notification with { IsSearchingDependencies = false };
            return await GetAllAsync(cancellationToken);
        }

        public Task<IReadOnlyList<DependencyNotification>> SynchronizeLoadOrderAsync(
            Game game, IReadOnlyList<Mod> mods, CancellationToken cancellationToken = default) =>
            GetAllAsync(cancellationToken);

        public Task<IReadOnlyList<DependencyNotification>> SynchronizeConflictAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            ModConflictCheckRecord record,
            CancellationToken cancellationToken = default) =>
            GetAllAsync(cancellationToken);

        public Task<bool> AcknowledgeAsync(string id, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
        {
            if (RejectAcknowledgement || _notification.Id != id || _notification.UpdatedAt != updatedAt)
                return Task.FromResult(false);
            _notification = _notification with { IsRead = true };
            return Task.FromResult(true);
        }

        public Task<DependencyNotificationRefreshResult> RefreshBackgroundAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DependencyNotificationRefreshResult { Notifications = [_notification], Issues = [] });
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

    private sealed class StubBagService : IBagService
    {
        public Exception? CreateFailure { get; init; }
        public BagActivationResult? ActivationResult { get; init; }

        public Task<IReadOnlyList<Bag>> GetByGameAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Bag>>([]);

        public Task<Bag> CreateAsync(
            Guid gameId,
            string name,
            IReadOnlyCollection<Guid>? modIds = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<Bag>(CreateFailure ?? new NotSupportedException());

        public Task<Bag> CreateAsync(
            Guid gameId,
            string name,
            IReadOnlyCollection<BagModSelection> selections,
            CancellationToken cancellationToken = default) =>
            Task.FromException<Bag>(CreateFailure ?? new NotSupportedException());

        public Task<Bag> UpdateAsync(
            Guid bagId,
            IReadOnlyCollection<Guid> modIds,
            CancellationToken cancellationToken = default) =>
            Task.FromException<Bag>(new NotSupportedException());

        public Task<Bag> UpdateAsync(
            Guid bagId,
            IReadOnlyCollection<BagModSelection> selections,
            CancellationToken cancellationToken = default) =>
            Task.FromException<Bag>(new NotSupportedException());

        public Task<Bag> UpdateAsync(
            Guid bagId,
            string name,
            IReadOnlyCollection<BagModSelection> selections,
            CancellationToken cancellationToken = default) =>
            Task.FromException<Bag>(new NotSupportedException());

        public Task<Bag> RenameAsync(
            Guid bagId,
            string name,
            CancellationToken cancellationToken = default) =>
            Task.FromException<Bag>(new NotSupportedException());

        public Task<bool> DeleteAsync(Guid bagId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task SetActiveAsync(
            Guid gameId,
            Guid? bagId,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<BagActivationResult> ActivateAsync(
            Guid gameId,
            Guid bagId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ActivationResult ?? new BagActivationResult { Success = false });

        public Task<BagActivationResult> DeactivateAsync(
            Guid gameId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new BagActivationResult { Success = false });

        public Task<BagActivationResult> PreflightAsync(
            Guid gameId,
            Guid bagId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new BagActivationResult { Success = false });
    }

    private sealed class StubModConflictCheckService : IModConflictCheckService
    {
        public ModConflictCheckRecord? CurrentCheck { get; init; }
        public ModConflictResolutionPlan? AppliedPlan { get; private set; }
        public Func<ModConflictResolutionPlan, Task>? ApplyCallback { get; init; }

        public Task<ModConflictCheckRecord> CheckAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            CurrentCheck is null
                ? throw new InvalidOperationException("The current conflict check was not configured.")
                : Task.FromResult(CurrentCheck);

        public Task<ModConflictCheckRecord> CheckCurrentContentWithoutPersistingAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            CheckAsync(game, mods, cancellationToken);

        public Task<ModConflictResolutionPlan> CreateResolutionPlanAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            IReadOnlyCollection<Guid>? candidateKeepModIds = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModConflictResolutionPlan
            {
                GameId = game.Id,
                KeepModId = Guid.Empty,
                RequiresUserConfirmation = false
            });

        public async Task<ModConflictApplyResult> ApplyResolutionAsync(
            Game game,
            IReadOnlyList<Mod> mods,
            ModConflictResolutionPlan plan,
            CancellationToken cancellationToken = default)
        {
            AppliedPlan = plan;
            if (ApplyCallback is not null)
                await ApplyCallback(plan);
            return new ModConflictApplyResult
            {
                Applied = true,
                Verified = true,
                DisabledModIds = plan.DisableModIds
            };
        }
    }

    private sealed class RecordingConnectService(IModRepository mods) : IConnectService
    {
        public int FindMatchesCount { get; private set; }
        public ConnectDetectionInput? LastInput { get; private set; }

        public Task<ModConnectSource?> GetSourceAsync(
            Guid gameId,
            Guid modId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ModConnectSource?>(null);

        public async Task<IReadOnlyList<ConnectDetectionInput>> GetDetectionInputsAsync(
            Guid gameId,
            CancellationToken cancellationToken = default)
        {
            var gameMods = await mods.GetByGameAsync(gameId, cancellationToken);
            return gameMods.Select(mod => new ConnectDetectionInput
            {
                ModId = mod.Id,
                GameId = mod.GameId,
                GameName = "Fixture Game",
                ModName = mod.Name,
                ArchivePath = mod.ArchivePath,
                ArchiveFileName = mod.ArchivePath is null ? null : Path.GetFileName(mod.ArchivePath),
                Identity = mod.Identity
            }).ToArray();
        }

        public Task<IReadOnlyList<ConnectPlatformLookupResult>> FindMatchesAsync(
            ConnectDetectionInput input,
            CancellationToken cancellationToken = default)
        {
            LastInput = input;
            FindMatchesCount++;
            return Task.FromResult<IReadOnlyList<ConnectPlatformLookupResult>>([]);
        }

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
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectPlatformLookupResult
            {
                Platform = input.ExistingSource?.Platform ?? ConnectPlatform.Unknown,
                Status = ConnectPlatformOperationStatus.InsufficientEvidence
            });

        public Task SetManualSourceAsync(
            ModConnectSource source,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class QueuedBackgroundTaskRunner : IBackgroundTaskRunner
    {
        public List<Func<CancellationToken, Task>> Queued { get; } = [];

        public Task RunAsync(
            Func<CancellationToken, Task> operation,
            CancellationToken cancellationToken = default)
        {
            Queued.Add(operation);
            return Task.CompletedTask;
        }

        public Task RunNextAsync()
        {
            var operation = Assert.Single(Queued);
            Queued.Clear();
            return operation(CancellationToken.None);
        }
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

        public Task<ModLoadOrderRecord> EvaluatePlannedAsync(
            Game game,
            IReadOnlyList<Mod> plannedMods,
            CancellationToken cancellationToken = default,
            IReadOnlySet<Guid>? staleIdentityModIds = null) =>
            Task.FromResult(Result);
    }

    private sealed class NotRunningGameDetector : IRunningGameDetector
    {
        public Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class CleanBagShieldResults : IModShieldResults
    {
        public Task InvalidateAsync(Mod mod, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordAsync(Mod mod, RelayShieldScanResult archive, RelayShieldScanResult? work,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ModShieldSummary> GetSummaryAsync(Guid gameId, IReadOnlyList<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModShieldSummary(mods.Count, mods.Count, 0, 0, 0));
    }

    private sealed class StubModLibraryService : IModLibraryService
    {
        public int ImportCount { get; private set; }
        public int DisableCount { get; private set; }
        public int InstallCount { get; private set; }
        public int RecoveryCount { get; private set; }
        public Task<IReadOnlyList<ModInstallRecoveryResult>>? RecoveryTask { get; init; }
        public TaskCompletionSource<bool>? RecoveryStarted { get; init; }
        public IOException? VerificationFailure { get; init; }
        public List<Guid> VerifiedModIds { get; } = [];
        public List<Guid> DisabledModIds { get; } = [];
        public List<Guid> InstalledModIds { get; } = [];
        public TaskCompletionSource<ModImportResult>? ImportGate { get; set; }
        public ModImportResult? ImportResult { get; set; }
        public Func<string, ModImportResult>? ImportResultFactory { get; set; }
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
            return ImportResultFactory?.Invoke(archivePath)
                ?? ImportResult
                ?? new ModImportResult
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
        public Task<ModImportResult> PrepareUpdateArchiveAsync(
            Game game, Mod existingMod, string archivePath,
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
            CancellationToken cancellationToken = default)
        {
            RecoveryStarted?.TrySetResult(true);
            return RecoveryTask ?? Task.FromResult<IReadOnlyList<ModInstallRecoveryResult>>([]);
        }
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
        public bool ReturnNullOnStage { get; init; }

        public string EnsureGameFolder(Game game) => Path.Combine(ModsDirectory, game.Id.ToString("N"));
        public string EnsureModFolder(Game game, Mod mod) =>
            Path.Combine(EnsureGameFolder(game), mod.Id.ToString("N"));
        public Task<string> StoreArchiveAsync(
            Game game,
            Mod mod,
            string sourceArchivePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(sourceArchivePath);
        public Task<IReadOnlyList<BackgroundVerificationIssue>> VerifyArchivesAsync(
            Game game,
            IReadOnlyCollection<Mod> mods,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BackgroundVerificationIssue>>([]);
        public Task RestoreArchiveAsync(
            Game game,
            Mod mod,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<bool> VerifyRecoveryCopyAsync(
            Game game,
            Mod mod,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public Task RemoveArchiveAsync(
            Game game,
            Mod mod,
            string archivePath,
            string expectedSha256,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public void DeleteMod(Game game, Mod mod) { }
        public ModWarehouseDeletion? StageDeleteMod(Game game, Mod mod)
        {
            StagedModIds.Add(mod.Id);
            if (ReturnNullOnStage)
                return null;

            return new ModWarehouseDeletion(
                Path.Combine(EnsureModFolder(game, mod), "source"),
                Path.Combine(EnsureGameFolder(game), $".relay-delete-{Guid.NewGuid():N}"));
        }
        public void RestoreStagedModDeletion(ModWarehouseDeletion deletion) => RestoreCount++;
        public ModWarehouseCommitResult CommitStagedModDeletion(ModWarehouseDeletion deletion)
        {
            CommitCount++;
            if (ThrowOnCommit)
                throw new IOException("Fixture archive commit failure.");
            return new ModWarehouseCommitResult(null);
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
        public required ModLoaderInstallResult PreparedResult { get; init; }
        public required ModLoaderInstallResult InstallResult { get; init; }
        public int InstallCalls { get; private set; }
        public bool BlockUntilCancelled { get; set; }
        public TaskCompletionSource InstallStarted { get; set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<IReadOnlyCollection<string>> ConfirmedExistingFiles { get; } = [];
        public List<bool> InstallationConfirmations { get; } = [];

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
            CancellationToken cancellationToken = default,
            bool installationConfirmed = false)
        {
            InstallCalls++;
            ConfirmedExistingFiles.Add(confirmedExistingFiles.ToArray());
            InstallationConfirmations.Add(installationConfirmed);
            InstallStarted.TrySetResult();
            if (BlockUntilCancelled)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return installationConfirmed ? InstallResult : PreparedResult;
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
