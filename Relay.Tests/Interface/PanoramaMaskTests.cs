using SkiaSharp;
using System.Xml.Linq;
using Xunit;

namespace Relay.Tests.Interface;

public sealed class PanoramaMaskTests
{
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
    public void NotificationActionsSeparateNormalRecoveryAndDangerousOperations()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var view = XDocument.Load(Path.Combine(root, "Relay.App", "Views", "MainWindow.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var buttons = view.Descendants(avalonia + "Button").ToArray();
        var actions = new[]
        {
            ("ClearSelectedNotificationCommand", "blue-action"),
            ("AcknowledgeDependencyNotificationCommand", "blue-action"),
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
                element => (string?)element.Attribute("Command") == $"{{Binding {command}}}");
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
            element => (string?)element.Attribute("Command") == "{Binding ShowDependencyDetailsCommand}");
        Assert.Null(details.Attribute("IsVisible"));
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
