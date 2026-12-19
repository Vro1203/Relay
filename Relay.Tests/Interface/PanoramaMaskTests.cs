using SkiaSharp;
using System.Globalization;
using System.Xml.Linq;
using Xunit;

namespace Relay.Tests.Interface;

public sealed class PanoramaMaskTests
{
    [Theory]
    [InlineData("AddGameModalView.axaml")]
    [InlineData("AddModModalView.axaml")]
    [InlineData("BagModalView.axaml")]
    public void EditingDialogsKeepTabNavigationWithinTheDialog(string fileName)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", fileName));
        XNamespace input = "using:Avalonia.Input";

        Assert.Equal("Cycle", (string?)view.Root?.Attribute(input + "KeyboardNavigation.TabNavigation"));
    }

    [Fact]
    public void DeleteGameConfirmationKeepsTabNavigationOnItsCancelAndDeleteActions()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var dialog = Assert.Single(view.Descendants(),
            element => (string?)element.Attribute(xaml + "Name") == "DeleteGameConfirmation");

        Assert.Equal("Cycle", (string?)dialog.Attribute("KeyboardNavigation.TabNavigation"));
        var cancel = Assert.Single(dialog.Descendants(),
            element => (string?)element.Attribute(xaml + "Name") == "CancelDeleteGameButton");
        Assert.Equal("{Binding CloseModalCommand}", (string?)cancel.Attribute("Command"));
    }

    [Fact]
    public void SmartDependencyPageActionResolvesAgainstWindowNotUserControl()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var button = Assert.Single(view.Descendants(avalonia + "Button"), element =>
            ((string?)element.Attribute("Command"))?.Contains("OpenSmartDependencyPageCommand", StringComparison.Ordinal) == true);
        Assert.Equal("{Binding $parent[Window].DataContext.OpenSmartDependencyPageCommand}",
            (string?)button.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)button.Attribute("CommandParameter"));
        Assert.Contains(button.Descendants(avalonia + "Path"), path => path.Attribute("Data") is not null);
    }

    [Fact]
    public void MainWindowDoesNotShowAStartupSplash()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var mainWindow = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var windowRoot = Assert.Single(mainWindow.Descendants(avalonia + "Grid"),
            element => (string?)element.Attribute(xaml + "Name") == "WindowRoot");
        Assert.DoesNotContain(windowRoot.Descendants(),
            element => element.Name.LocalName == "RelaySplashView");
        Assert.DoesNotContain(windowRoot.Elements(),
            element => (string?)element.Attribute(xaml + "Name") == "StartupSplash");

        var startupError = Assert.Single(windowRoot.Elements(avalonia + "Grid"),
            element => (string?)element.Attribute(xaml + "Name") == "StartupError");
        Assert.Equal("False", (string?)startupError.Attribute("IsVisible"));
        Assert.Contains(startupError.Descendants(avalonia + "Button"),
            button => (string?)button.Attribute("Click") == "OnCloseAfterError");
    }

    [Fact]
    public void GamePlatformMenuIsAnchoredAndDismissibleWithoutExpandingTheForm()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "AddGameModalView.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var menu = Assert.Single(view.Descendants(avalonia + "Popup"));

        Assert.Equal("{Binding #PlatformPicker}", (string?)menu.Attribute("PlacementTarget"));
        Assert.Equal("{Binding IsPlatformDropdownOpen, Mode=TwoWay}", (string?)menu.Attribute("IsOpen"));
        Assert.Equal("True", (string?)menu.Attribute("IsLightDismissEnabled"));
        var options = Assert.Single(view.Descendants(avalonia + "ItemsControl"),
            element => (string?)element.Attribute("ItemsSource") == "{Binding PlatformOptions}");
        Assert.Contains(menu.Descendants(), element => element == options);
        var option = Assert.Single(options.Descendants(avalonia + "Button"));
        Assert.Equal("{Binding $parent[ItemsControl].DataContext.SelectPlatformCommand}",
            (string?)option.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)option.Attribute("CommandParameter"));
    }

    [Fact]
    public void ModHeaderUsesDialogDimmingBehindGameAndEngineText()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "ModLibraryView.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace controls = "using:Relay.App.Controls";

        var dimming = Assert.Single(view.Descendants(controls + "DialogTextDimmingLayer"));
        Assert.Equal("{Binding #GameHeaderText}", (string?)dimming.Attribute("Target"));
        var textHost = Assert.Single(view.Descendants(avalonia + "StackPanel"),
            element => (string?)element.Attribute(xaml + "Name") == "GameHeaderText");
        Assert.Same(dimming.Parent, textHost.Parent);
        Assert.Null(dimming.Attribute("Grid.Column"));
        Assert.Equal("2", (string?)dimming.Attribute("Grid.ColumnSpan"));
        Assert.Contains(dimming.ElementsAfterSelf(), element => element == textHost);
        Assert.Contains(textHost.Elements(avalonia + "TextBlock"),
            text => (string?)text.Attribute("Text") == "{Binding SelectedGame.Name}");
        Assert.Contains(textHost.Elements(avalonia + "TextBlock"),
            text => (string?)text.Attribute("Text") == "{Binding SelectedGame.EngineName}");
    }

    [Fact]
    public void ModLibraryViewportReservesSpaceForThePinnedEnginePanel()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var modLibrary = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "ModLibraryView.axaml"));
        var mainWindow = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var scroll = Assert.Single(modLibrary.Descendants(avalonia + "ScrollViewer"),
            element => (string?)element.Attribute(xaml + "Name") == "ModLibraryScroll");
        var scrollMargin = ((string?)scroll.Attribute("Margin") ?? string.Empty)
            .Split(',')
            .Select(value => double.Parse(value, CultureInfo.InvariantCulture))
            .ToArray();
        var enginePanel = Assert.Single(mainWindow.Descendants(avalonia + "Grid"),
            element => (string?)element.Attribute("IsVisible") == "{Binding IsModLibraryVisible}"
                && (string?)element.Attribute("Width") == "270"
                && (string?)element.Attribute("Height") == "132");
        var panelHeight = double.Parse((string)enginePanel.Attribute("Height")!, CultureInfo.InvariantCulture);
        var panelBottomMargin = double.Parse(
            ((string)enginePanel.Attribute("Margin")!).Split(',').Last(),
            CultureInfo.InvariantCulture);

        Assert.Equal(4, scrollMargin.Length);
        Assert.True(scrollMargin[3] >= panelHeight + panelBottomMargin);
    }

    [Fact]
    public void NotificationIndicatorBlursWithTheBackdropWithoutBlurringItsPopup()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var indicator = Assert.Single(view.Descendants(avalonia + "Grid"),
            element => (string?)element.Attribute(xaml + "Name") == "NotificationIndicator");

        Assert.Contains(indicator.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute(xaml + "Name") == "NotificationButton");
        Assert.Contains(indicator.Descendants(avalonia + "Border"),
            element => (string?)element.Attribute("IsVisible") == "{Binding HasUnreadNotifications}");
        var blur = Assert.Single(indicator.Elements(avalonia + "Grid.Effect")
            .Elements(avalonia + "BlurEffect"));
        Assert.Equal("{Binding AmbientBlurRadius}", (string?)blur.Attribute("Radius"));
        Assert.Empty(indicator.Descendants(avalonia + "Popup"));
        Assert.Contains(indicator.Parent!.Elements(avalonia + "Popup"),
            element => (string?)element.Attribute(xaml + "Name") == "NotificationsPopup");
    }

    [Fact]
    public void NotificationsPopupHasDynamicPushClearButtonInHeader()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var button = Assert.Single(view.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Command") == "{Binding ClearAllNotificationsCommand}");
        Assert.Equal("1", (string?)button.Attribute("Grid.Column"));
        Assert.Contains("dynamic-push", ((string?)button.Attribute("Classes") ?? "").Split(' '));
        Assert.Contains("notification-action", ((string?)button.Attribute("Classes") ?? "").Split(' '));
        Assert.Contains(button.Descendants(avalonia + "Path"), _ => true);
    }

    [Fact]
    public void UpdateNotificationUsesVersionCardAndPreparedDynamicPushActions()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var surface = Assert.Single(view.Descendants(avalonia + "ContentControl"),
            element => ((string?)element.Attribute("Classes") ?? "").Contains("notifications-popup"));
        Assert.Equal("{Binding NotificationPopupWidth}", (string?)surface.Attribute("Width"));
        Assert.Contains(surface.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding SelectedNotification.DisplayTitle}");
        Assert.Contains(surface.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "Co nowego?");
        Assert.Contains(surface.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding SelectedNotification.UpdatePlatformLabel}");
        Assert.Contains(surface.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding SelectedNotification.UpdateAuthorDisplay, StringFormat='Autor: {0}'}");
        Assert.Contains(surface.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding SelectedNotification.UpdateCompatibilityDisplay}");
        Assert.Contains(surface.Descendants(avalonia + "TextBlock"),
            element => ((string?)element.Attribute("Text") ?? "").Contains("Używanie starszej wersji jest dozwolone."));
        Assert.DoesNotContain(surface.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Command") == "{Binding ApplySelectedModUpdateCommand}");

        var entry = Assert.Single(surface.Descendants(avalonia + "Border"),
            element => (string?)element.Attribute("Classes") == "notification-entry");
        foreach (var (label, command) in new[]
        {
            ("NIC NIE RÓB", "{Binding $parent[Window].DataContext.DismissUpdateNotificationCommand}"),
            ("SZCZEGÓŁY", "{Binding $parent[Window].DataContext.SelectNotificationCommand}"),
            ("OTWÓRZ STRONĘ", "{Binding $parent[Window].DataContext.OpenUpdatePageCommand}")
        })
        {
            var button = Assert.Single(entry.Descendants(avalonia + "Button"),
                element => (string?)element.Attribute("Content") == label);
            Assert.Equal(command, (string?)button.Attribute("Command"));
            Assert.Equal(label == "OTWÓRZ STRONĘ"
                ? "{Binding HasUpdatePage}"
                : "{Binding IsAvailableUpdateNotification}", (string?)button.Attribute("IsVisible"));
            Assert.Contains("dynamic-push", ((string?)button.Attribute("Classes") ?? "").Split(' '));
        }
    }

    [Fact]
    public void NotificationDetailsKeepActionFooterOutsideScrollableInformation()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var surface = Assert.Single(view.Descendants(avalonia + "ContentControl"),
            element => ((string?)element.Attribute("Classes") ?? "").Contains("notifications-popup"));
        var details = Assert.Single(surface.Descendants(avalonia + "Grid"),
            element => (string?)element.Attribute("RowDefinitions") == "Auto,Auto,*,Auto");
        var scroll = Assert.Single(details.Descendants(avalonia + "ScrollViewer"),
            element => (string?)element.Attribute(xaml + "Name") == "NotificationDetailsScroll");
        var footer = Assert.Single(details.Elements(avalonia + "Border"),
            element => (string?)element.Attribute("Classes") == "notification-action-footer");

        Assert.Equal("2", (string?)scroll.Attribute("Grid.Row"));
        Assert.Equal("3", (string?)footer.Attribute("Grid.Row"));
        Assert.Contains(footer.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Content") == "OTWÓRZ STRONĘ");
        Assert.Contains(footer.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Content") == "SZCZEGÓŁY");
        Assert.Contains(footer.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Command")
                == "{Binding DismissUpdateNotificationCommand}");
        Assert.Contains(footer.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Command") == "{Binding ClearSelectedNotificationCommand}");
        Assert.Contains(footer.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Command") == "{Binding AcknowledgeDependencyNotificationCommand}");
        Assert.Equal("660", (string?)surface.Attribute("MaxHeight"));
    }

    [Fact]
    public void NotificationListShowsReadableTitleContextAndCause()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";

        Assert.Contains(view.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding DisplayTitle}");
        Assert.Contains(view.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding ContextSummary}");
        Assert.Contains(view.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding ListCause}");
        var activate = Assert.Single(view.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Command")
                == "{Binding ActivateRequiredDependencyModCommand}");
        Assert.Equal("{Binding CanActivateRequiredDependencyMod}", (string?)activate.Attribute("IsVisible"));
        Assert.Contains("dynamic-push", ((string?)activate.Attribute("Classes") ?? "").Split(' '));
    }

    [Fact]
    public void DialogTextDimmingIsBetweenTheAnimatedGridAndTheDialogContent()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var theme = XDocument.Load(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace controls = "using:Relay.App.Controls";
        var template = Assert.Single(theme.Descendants(avalonia + "ControlTemplate"),
            element => element.Descendants(controls + "AnimatedGridBackground").Any());
        var templateChildren = template.Descendants(avalonia + "Grid").First().Elements().ToArray();

        Assert.Equal("AnimatedGridBackground", templateChildren[0].Name.LocalName);
        Assert.Equal("DialogTextDimmingLayer", templateChildren[1].Name.LocalName);
        Assert.Equal("Border", templateChildren[2].Name.LocalName);
    }

    [Fact]
    public void ButtonsWithVisualTextExposeExplicitAccessibleNames()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "Relay.App", "Views"), "*.axaml"))
        {
            var view = XDocument.Load(path);
            foreach (var button in view.Descendants(avalonia + "Button"))
            {
                if (button.Attribute("Content") is not null ||
                    !button.Descendants(avalonia + "TextBlock").Any(text => text.Attribute("Text") is not null))
                    continue;

                Assert.False(string.IsNullOrWhiteSpace((string?)button.Attribute("AutomationProperties.Name")),
                    $"A text button in {Path.GetFileName(path)} has no accessible name.");
            }
        }
    }

    [Fact]
    public void GameCardIconActionsHaveGameSpecificAccessibleNames()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "GameLibraryView.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var buttons = view.Descendants(avalonia + "Button").ToArray();
        var options = Assert.Single(buttons, button =>
            ((string?)button.Attribute("Classes") ?? "").Split(' ').Contains("game-options-button"));
        Assert.Contains("Opcje gry: {0}", (string?)options.Attribute("AutomationProperties.Name"));

        var libraries = buttons.Where(button =>
            ((string?)button.Attribute("Classes") ?? "").Split(' ').Contains("mod-library-entry-button")).ToArray();
        Assert.NotEmpty(libraries);
        Assert.All(libraries, button =>
            Assert.Contains("{0}", (string?)button.Attribute("AutomationProperties.Name")));
    }

    [Fact]
    public void ModDropZoneSupportsFileSelectionAndDragDrop()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "AddModModalView.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace input = "using:Avalonia.Input";
        var dropZone = Assert.Single(view.Descendants(avalonia + "Button"),
            button => (string?)button.Attribute("Classes") == "drop-zone");

        Assert.Equal("{Binding ChooseModFilesCommand}", (string?)dropZone.Attribute("Command"));
        Assert.Equal("True", (string?)dropZone.Attribute(input + "DragDrop.AllowDrop"));
        Assert.False(string.IsNullOrWhiteSpace((string?)dropZone.Attribute("AutomationProperties.Name")));
    }

    [Fact]
    public void DialogHaloSharesTheGameMenuShadowWithoutBeingClippedByItsHosts()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var theme = XDocument.Load(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var surface = Assert.Single(theme.Root!.Elements(avalonia + "Style"),
            style => (string?)style.Attribute("Selector") == "ContentControl.modal-surface");
        Assert.Contains(surface.Elements(avalonia + "Setter"),
            setter => (string?)setter.Attribute("Property") == "ClipToBounds"
                && (string?)setter.Attribute("Value") == "False");
        var modView = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "AddModModalView.axaml"));
        Assert.Equal("False", (string?)modView.Root!.Attribute("ClipToBounds"));

        var sharedGlow = Assert.Single(theme.Root.Elements(avalonia + "Style"),
            style => (string?)style.Attribute("Selector") ==
                "Border.game-options-menu, ContentControl.modal-surface /template/ Border#DialogFrame");
        Assert.Contains(sharedGlow.Elements(avalonia + "Setter"),
            setter => (string?)setter.Attribute("Property") == "BoxShadow");
        Assert.Contains(theme.Root.Elements(avalonia + "Style"),
            style => (string?)style.Attribute("Selector") ==
                "Window.soft-shadow-disabled ContentControl.modal-surface /template/ Border#DialogFrame");
    }

    [Fact]
    public void DialogsMenusAndGameIconsUseTheNotificationNeonFrame()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var theme = XDocument.Load(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Style(string selector) => Assert.Single(theme.Root!.Elements(avalonia + "Style"),
            style => (string?)style.Attribute("Selector") == selector);
        string? Value(XElement style, string property) =>
            (string?)Assert.Single(style.Elements(avalonia + "Setter"),
                setter => (string?)setter.Attribute("Property") == property).Attribute("Value");

        var notification = Style("Border.notification-neon-frame");
        var shadow = Value(notification, "BoxShadow");
        var dialogs = Style("ContentControl.modal-surface");
        var menu = Style("Border.game-options-menu");
        var platform = Style("Border.platform-menu");
        var icon = Style("Border.mod-library-game-icon");
        var iconHover = Style("Border.mod-library-game-icon:pointerover");
        foreach (var style in new[] { dialogs, menu, platform, iconHover })
            Assert.Equal("{StaticResource NotificationNeonFrameBrush}", Value(style, "BorderBrush"));
        Assert.Equal(shadow, Value(platform, "BoxShadow"));
        Assert.Equal("Transparent", Value(icon, "BorderBrush"));
        Assert.Equal("0 0 0 0 #00000000", Value(icon, "BoxShadow"));
        Assert.Equal(shadow, Value(iconHover, "BoxShadow"));
        var headerIcon = Style("Border.mod-library-game-icon.library-header-icon");
        Assert.Equal("{StaticResource NotificationNeonFrameBrush}", Value(headerIcon, "BorderBrush"));
        Assert.Equal(shadow, Value(headerIcon, "BoxShadow"));
        Assert.Equal("0 0 0 0 #00000000", Value(
            Style("Window.soft-shadow-disabled Border.mod-library-game-icon.library-header-icon"), "BoxShadow"));
        Assert.Equal(shadow, Value(Style(
            "Border.game-options-menu, ContentControl.modal-surface /template/ Border#DialogFrame"), "BoxShadow"));
        var inactiveCardIcon = Style("Border.game-card Border.game-icon-glow.game-library-icon, Border.game-card.focused Border.game-icon-glow.game-library-icon");
        Assert.Equal("Transparent", Value(inactiveCardIcon, "BorderBrush"));
        Assert.Equal("0 0 0 0 #00000000", Value(inactiveCardIcon, "BoxShadow"));
        var cardIcon = Style("Border.game-card:pointerover Border.game-icon-glow.game-library-icon");
        Assert.Equal("{StaticResource NotificationNeonFrameBrush}", Value(cardIcon, "BorderBrush"));
        Assert.Equal(shadow, Value(cardIcon, "BoxShadow"));
        Assert.Equal("0 0 0 0 #00000000", Value(
            Style("Window.soft-shadow-disabled Border.game-card:pointerover Border.game-icon-glow.game-library-icon"), "BoxShadow"));
        var gameLibrary = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "GameLibraryView.axaml"));
        Assert.Contains(gameLibrary.Descendants(avalonia + "Border"),
            element => (string?)element.Attribute("Classes") == "game-icon-glow game-library-icon");
        var main = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        var conflict = Assert.Single(main.Descendants(avalonia + "Grid"),
            element => (string?)element.Attribute("IsVisible") == "{Binding IsConflictResolutionModalOpen}");
        Assert.Contains(conflict.Elements(avalonia + "ContentControl"),
            element => (string?)element.Attribute("Classes") == "modal-surface");
    }

    [Fact]
    public void GameIconGlowHasSpaceWithinBlurHosts()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var library = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "GameLibraryView.axaml"));
        var modLibrary = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "ModLibraryView.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var frameHost = Assert.Single(library.Descendants(avalonia + "Grid"),
            grid => (string?)grid.Attribute("Classes") == "game-card-frame-host");
        Assert.Equal("40", (string?)frameHost.Attribute("Margin"));
        var effectHost = Assert.IsType<XElement>(frameHost.Parent);
        Assert.Equal("168", (string?)effectHost.Attribute("Height"));
        Assert.Equal("False", (string?)effectHost.Attribute("ClipToBounds"));
        Assert.Contains(effectHost.Elements(avalonia + "Grid.Effect")
                .Descendants(avalonia + "MultiBinding"),
            binding => (string?)binding.Attribute("Converter") == "{StaticResource ScrollViewportEdgeBlurConverter}");

        var header = Assert.Single(modLibrary.Descendants(avalonia + "Grid"),
            grid => (string?)grid.Attribute(xaml + "Name") == "ModHeaderRow");
        Assert.Equal("False", (string?)header.Attribute("ClipToBounds"));
        Assert.Contains(header.Descendants(avalonia + "Border"),
            border => (string?)border.Attribute("Classes") == "mod-library-game-icon library-header-icon");
        var headerEffect = Assert.Single(header.Elements(avalonia + "Grid"));
        Assert.Equal("-40", (string?)headerEffect.Attribute("Margin"));
        Assert.Equal("False", (string?)headerEffect.Attribute("ClipToBounds"));
        Assert.Contains(headerEffect.Elements(avalonia + "Grid.Effect"), effect => effect.Elements(avalonia + "BlurEffect").Any());
    }

    [Fact]
    public void GameLibraryScrollFadesAndBlursCardsAtBothEdges()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var library = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "GameLibraryView.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var scroll = Assert.Single(library.Descendants(avalonia + "ScrollViewer"),
            element => (string?)element.Attribute(xaml + "Name") == "GameLibraryScroll");
        var mask = Assert.Single(scroll.Elements(avalonia + "ScrollViewer.OpacityMask")
            .Elements(avalonia + "MultiBinding"));
        Assert.Equal("{StaticResource ScrollViewportEdgeFadeConverter}", (string?)mask.Attribute("Converter"));
        Assert.Equal(new[] { "Offset", "Viewport", "Extent" },
            mask.Elements(avalonia + "Binding").Select(binding => (string?)binding.Attribute("Path")));
        Assert.All(mask.Elements(avalonia + "Binding"),
            binding => Assert.Equal("GameLibraryScroll", (string?)binding.Attribute("ElementName")));

        var list = Assert.Single(scroll.Descendants(avalonia + "ItemsControl"),
            element => (string?)element.Attribute(xaml + "Name") == "GameLibraryList");
        var blur = Assert.Single(list.Descendants(avalonia + "MultiBinding"),
            binding => (string?)binding.Attribute("Converter") == "{StaticResource ScrollViewportEdgeBlurConverter}");
        Assert.Equal("GameLibraryScroll", (string?)blur.Elements(avalonia + "Binding").First().Attribute("ElementName"));
        Assert.Equal("GameLibraryList", (string?)blur.Elements(avalonia + "Binding").ElementAt(2).Attribute("ElementName"));
    }

    [Fact]
    public void NotificationListAndDetailsUseScrollEdgeFadeAndBlur()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        foreach (var name in new[] { "NotificationListScroll", "NotificationDetailsScroll" })
        {
            var scroll = Assert.Single(view.Descendants(avalonia + "ScrollViewer"),
                element => (string?)element.Attribute(xaml + "Name") == name);
            Assert.Equal("Hidden", (string?)scroll.Attribute("VerticalScrollBarVisibility"));
            var mask = Assert.Single(scroll.Elements(avalonia + "ScrollViewer.OpacityMask")
                .Elements(avalonia + "MultiBinding"));
            Assert.Equal("{StaticResource ScrollViewportEdgeFadeConverter}", (string?)mask.Attribute("Converter"));
            Assert.Equal(new[] { "Offset", "Viewport", "Extent" },
                mask.Elements(avalonia + "Binding").Select(binding => (string?)binding.Attribute("Path")));
            Assert.All(mask.Elements(avalonia + "Binding"),
                binding => Assert.Equal(name, (string?)binding.Attribute("ElementName")));
            Assert.Contains(scroll.Descendants(avalonia + "MultiBinding"),
                binding => (string?)binding.Attribute("Converter") == "{StaticResource ScrollViewportEdgeBlurConverter}");
        }
    }

    [Fact]
    public void NotificationPopupCoversAnimatedModalGrid()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var theme = XDocument.Load(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var style = Assert.Single(theme.Root!.Elements(avalonia + "Style"),
            element => (string?)element.Attribute("Selector")
                == "ContentControl.modal-surface.notifications-popup /template/ Border#DialogFrame");
        var background = (string?)Assert.Single(style.Elements(avalonia + "Setter"),
            setter => (string?)setter.Attribute("Property") == "Background").Attribute("Value");
        Assert.Equal("#FF101010", background);
    }

    [Fact]
    public void NotificationCardsGlowOrangeOnlyWhileHovered()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var theme = XDocument.Load(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Style(string selector) => Assert.Single(theme.Root!.Elements(avalonia + "Style"),
            element => (string?)element.Attribute("Selector") == selector);
        string? Value(XElement style, string property) =>
            (string?)Assert.Single(style.Elements(avalonia + "Setter"),
                setter => (string?)setter.Attribute("Property") == property).Attribute("Value");

        var idle = Style("Border.notification-entry");
        var read = Style("Border.notification-entry.read");
        var hover = Style("Border.notification-entry:pointerover");
        Assert.Equal("#865C4937", Value(idle, "BorderBrush"));
        Assert.Equal("0 0 0 0 #00000000", Value(idle, "BoxShadow"));
        Assert.Equal("#FF292929", Value(read, "Background"));
        Assert.Equal("#997A7A7A", Value(read, "BorderBrush"));
        Assert.DoesNotContain(read.Elements(avalonia + "Setter"),
            setter => (string?)setter.Attribute("Property") == "Opacity");
        Assert.Equal("{StaticResource NotificationNeonFrameBrush}", Value(hover, "BorderBrush"));
        Assert.Equal(Value(Style("Grid.game-card-frame-host:pointerover Border.game-card-neon-frame"), "BoxShadow"),
            Value(hover, "BoxShadow"));
        Assert.Equal("scale(1)", Value(idle, "RenderTransform"));
        Assert.Equal("scale(1.015)", Value(hover, "RenderTransform"));
        Assert.Contains(idle.Descendants(avalonia + "TransformOperationsTransition"),
            transition => (string?)transition.Attribute("Duration") == "0:0:0.14");
        Assert.Equal("0 0 0 0 #00000000", Value(
            Style("Window.soft-shadow-disabled Border.notification-entry:pointerover"), "BoxShadow"));

        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        var entry = Assert.Single(view.Descendants(avalonia + "Border"),
            element => ((string?)element.Attribute("Classes") ?? "").Split(' ').Contains("notification-entry"));
        Assert.Equal("{Binding IsRead}", (string?)entry.Attribute("Classes.read"));
        var notificationList = Assert.Single(view.Descendants(avalonia + "ItemsControl"),
            element => (string?)element.Attribute(xaml + "Name") == "NotificationListContent");
        Assert.Equal("36", (string?)notificationList.Attribute("Margin"));
    }

    [Fact]
    public void LoadOrderNotRequiredDialogShowsOnlyConfirmationAction()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var surface = Assert.Single(view.Descendants(avalonia + "ContentControl"),
            element => ((string?)element.Attribute("Classes") ?? "").Contains("load-order-modal"));
        var section = Assert.Single(surface.Descendants(avalonia + "StackPanel"),
            element => (string?)element.Attribute("IsVisible") == "{Binding IsLoadOrderWarningVisible}"
                && element.Descendants(avalonia + "TextBlock")
                    .Any(text => (string?)text.Attribute("Text") == "Jeśli posortujesz:"));
        Assert.NotNull(section);

        var warningActions = Assert.Single(surface.Descendants(avalonia + "Grid"),
            element => (string?)element.Attribute("IsVisible") == "{Binding IsLoadOrderWarningVisible}"
                && element.Descendants(avalonia + "Button")
                    .Any(button => button.Descendants(avalonia + "TextBlock")
                        .Any(text => (string?)text.Attribute("Text") == "POSORTUJ")));
        Assert.Contains(warningActions.Descendants(avalonia + "Button"), button =>
            button.Descendants(avalonia + "TextBlock")
                .Any(text => (string?)text.Attribute("Text") == "POSORTUJ"));
        var buttons = surface.Descendants(avalonia + "Button").ToArray();
        Assert.Contains(buttons, button =>
            (string?)button.Attribute("IsVisible") == "{Binding IsLoadOrderNotRequired}"
            && button.Descendants(avalonia + "TextBlock")
                .Any(text => (string?)text.Attribute("Text") == "OK"));

        var icon = Assert.Single(surface.Descendants(avalonia + "Viewbox"));
        var canvas = Assert.Single(icon.Elements(avalonia + "Canvas"));
        var paths = canvas.Elements(avalonia + "Path").ToArray();
        Assert.Equal(2, paths.Length);
        Assert.Contains(paths, path => (string?)path.Attribute("IsVisible") == "{Binding IsLoadOrderNotRequired}");
        Assert.Contains(paths, path => (string?)path.Attribute("IsVisible") == "{Binding IsLoadOrderWarningVisible}");
        Assert.All(paths, path =>
        {
            Assert.Equal((string?)canvas.Attribute("Width"), (string?)path.Attribute("Width"));
            Assert.Equal((string?)canvas.Attribute("Height"), (string?)path.Attribute("Height"));
        });
    }

    [Fact]
    public void NotificationActionsSeparateNormalRecoveryAndDangerousOperations()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var buttons = view.Descendants(avalonia + "Button").ToArray();
        var actions = new[]
        {
            ("ClearSelectedNotificationCommand", "blue-action"),
            ("AcknowledgeDependencyNotificationCommand", "destructive-action"),
            ("ShowDependencyDetailsCommand", "blue-action"),
            ("CloseRestoreConfirmationCommand", "blue-action"),
            ("CloseDeploymentRecoveryConfirmationCommand", "blue-action"),
            ("ConfirmDeploymentRecoveryCommand", "green-action"),
            ("OpenRestoreConfirmationCommand", "destructive-action"),
            ("OpenWindowsProtectionHistoryCommand", "destructive-action")
        };
        foreach (var (command, semanticClass) in actions)
        {
            var button = Assert.Single(buttons,
                element => (string?)element.Attribute("Command") == $"{{Binding {command}}}"
                    && (command != "ShowDependencyDetailsCommand"
                        || (string?)element.Attribute("IsVisible") == "{Binding !IsAvailableUpdateSelected}"));
            var classes = ((string?)button.Attribute("Classes") ?? "").Split(' ');
            Assert.Contains(semanticClass, classes);
            Assert.Contains("notification-action", classes);
            Assert.Contains("dynamic-push", classes);
        }
        var repair = Assert.Single(buttons,
            element => (string?)element.Attribute("Click") == "OnDeploymentRecoveryButtonClick");
        Assert.Contains("green-action", ((string?)repair.Attribute("Classes") ?? "").Split(' '));
    }

    [Fact]
    public void NotificationListUsesSeparateInspectAndIgnoreActionsAndAllDetailsHaveSources()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var entry = Assert.Single(view.Descendants(avalonia + "Border"),
            element => (string?)element.Attribute("Classes") == "notification-entry");
        var inspect = Assert.Single(entry.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Content") == "SPRAWDŹ");
        var ignore = Assert.Single(entry.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Content") == "IGNORUJ");
        Assert.Contains("blue-action", (string)inspect.Attribute("Classes")!);
        Assert.Contains("destructive-action", (string)ignore.Attribute("Classes")!);
        Assert.Equal("{Binding $parent[Window].DataContext.IgnoreNotificationCommand}",
            (string?)ignore.Attribute("Command"));
        Assert.Contains(view.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding SelectedNotification.WhatHappened}");
        Assert.Contains(view.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding SelectedNotification.RecommendedAction}");
        Assert.Contains(view.Descendants(avalonia + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding SelectedNotification.DiagnosticDetails}");
        var details = Assert.Single(view.Descendants(avalonia + "Button"),
            element => (string?)element.Attribute("Command") == "{Binding ShowDependencyDetailsCommand}"
                && (string?)element.Attribute("IsVisible") == "{Binding !IsAvailableUpdateSelected}");
        Assert.Equal("{Binding !IsAvailableUpdateSelected}", (string?)details.Attribute("IsVisible"));
    }

    [Fact]
    public void ModReverifyLabelsAreButtonHoverOnlyAndNotHitTestTargets()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = File.ReadAllText(Path.Combine(root, "Relay.App", "Views", "ModLibraryView.axaml"));
        var theme = File.ReadAllText(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));

        Assert.Equal(3, CountOccurrences(view, "Classes=\"mod-reverify-label\""));
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(
            view,
            "<Border[^>]*Classes=\"mod-reverify-label\"[^>]*IsHitTestVisible=\"False\"",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1)).Count);
        Assert.Contains("PointerEntered=\"OnModReverifyPointerEntered\"", view);
        Assert.Contains("PointerExited=\"OnModReverifyPointerExited\"", view);
        Assert.Contains("PointerEntered=\"OnModScanPointerEntered\"", view);
        Assert.Contains("PointerExited=\"OnModScanPointerExited\"", view);
        Assert.Contains("PointerEntered=\"OnModSortPointerEntered\"", view);
        Assert.Contains("PointerExited=\"OnModSortPointerExited\"", view);
        Assert.Contains("Grid.mod-reverify-host.mod-reverify-hovered Border.mod-reverify-label", theme);
        Assert.DoesNotContain("Grid.mod-reverify-host:pointerover Border.mod-reverify-label", theme);
    }

    [Fact]
    public void ModToolbarLabelsExpandAndAlignWithDynamicPushButtons()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var theme = XDocument.Load(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";

        XElement Style(string selector) => Assert.Single(theme.Descendants(avalonia + "Style"),
            element => (string?)element.Attribute("Selector") == selector);
        string? Value(XElement style, string property) =>
            (string?)Assert.Single(style.Elements(avalonia + "Setter"),
                element => (string?)element.Attribute("Property") == property).Attribute("Value");

        var label = Style("Border.mod-reverify-label");
        var hovered = Style("Grid.mod-reverify-host.mod-reverify-hovered Border.mod-reverify-label");
        var transitions = Style("Grid.mod-reverify-host Border.mod-reverify-label");
        var button = Style("Button.dynamic-push");

        Assert.Equal("0", Value(label, "Width"));
        Assert.True(double.Parse(Value(hovered, "Width")!, System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.Contains(transitions.Descendants(avalonia + "DoubleTransition"),
            transition => (string?)transition.Attribute("Property") == "Width");
        Assert.Equal(Value(button, "Margin")!.Split(',')[3], Value(label, "Margin")!.Split(',')[3]);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var start = 0;
        while ((start = text.IndexOf(value, start, StringComparison.Ordinal)) >= 0)
        {
            count++;
            start += value.Length;
        }
        return count;
    }

    [Fact]
    public void MaskHasSoftIrregularUpperEdgeAndOpaqueCenter()
    {
        using var mask = SKBitmap.Decode(Path.Combine(AppContext.BaseDirectory, "panorama-edge-mask.png"));
        Assert.NotNull(mask);

        var columns = new[] { 0.25, 0.35, 0.45, 0.55, 0.65, 0.75 }
            .Select(position => (int)(mask.Width * position))
            .ToArray();
        var upperAlpha = columns.Select(x => mask.GetPixel(x, 40).Alpha).ToArray();
        Assert.True(upperAlpha.Max() - upperAlpha.Min() > 40);

        foreach (var x in columns)
        {
            var alpha = Enumerable.Range(0, 150).Select(y => (int)mask.GetPixel(x, y).Alpha).ToArray();
            Assert.True(alpha.Count(value => value > 10 && value < 245) >= 30);
            Assert.True(alpha.Zip(alpha.Skip(1), (a, b) => Math.Abs(a - b)).Max() <= 15);
            Assert.True(mask.GetPixel(x, 59).Alpha >= 242);
            Assert.Equal(byte.MaxValue, mask.GetPixel(x, 150).Alpha);
        }

        for (var x = 0; x < mask.Width; x++)
            Assert.Equal(byte.MaxValue, mask.GetPixel(x, 70).Alpha);
    }

    [Fact]
    public void BackgroundBlurIsLimitedToThePanoramaTransition()
    {
        using var panorama = SKBitmap.Decode(Path.Combine(AppContext.BaseDirectory, "panorama-edge-mask.png"));
        using var blur = SKBitmap.Decode(Path.Combine(AppContext.BaseDirectory, "panorama-blur-mask.png"));
        Assert.NotNull(panorama);
        Assert.NotNull(blur);
        Assert.Equal(panorama.Width, blur.Width);
        Assert.Equal(panorama.Height, blur.Height);

        var hasTransition = false;
        for (var y = 0; y < panorama.Height; y += 4)
        {
            for (var x = 0; x < panorama.Width; x += 8)
            {
                var alpha = panorama.GetPixel(x, y).Alpha;
                var blurAlpha = blur.GetPixel(x, y).Alpha;
                var expected = (int)Math.Round(4d * alpha * (255 - alpha) / 255);
                Assert.InRange((int)blurAlpha, expected - 1, expected + 1);
                if (alpha is 0 or 255)
                    Assert.Equal(0, blurAlpha);
                else if (alpha is > 100 and < 155 && blurAlpha > 240)
                    hasTransition = true;
            }
        }

        Assert.True(hasTransition);
    }
}
