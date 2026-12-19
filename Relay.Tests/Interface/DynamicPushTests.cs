using Avalonia.Controls;
using Relay.App.Controls;
using System.Xml.Linq;
using Xunit;

namespace Relay.Tests.Interface;

public sealed class DynamicPushTests
{
    [Fact]
    public void ReleaseKeepsFaceDownAndDisablingClearsIt()
    {
        var button = new Button();
        DynamicPush.SetEnabled(button, true);

        SetPressed(button, true);
        Assert.Contains("dynamic-push-down", button.Classes);
        SetPressed(button, false);
        Assert.Contains("dynamic-push-down", button.Classes);
        SetPressed(button, true);
        Assert.Contains("dynamic-push-down", button.Classes);

        DynamicPush.SetEnabled(button, false);
        Assert.DoesNotContain("dynamic-push-down", button.Classes);
    }

    [Fact]
    public void RepressCancelsReturningState()
    {
        var button = new Button();
        DynamicPush.SetEnabled(button, true);
        button.Classes.Add("dynamic-push-returning");

        SetPressed(button, true);

        Assert.DoesNotContain("dynamic-push-returning", button.Classes);
        Assert.Contains("dynamic-push-down", button.Classes);
        DynamicPush.SetEnabled(button, false);
    }

    [Fact]
    public void SharedButtonTemplatesUseTheSameSoftPushAndSpringReturn()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var theme = XDocument.Load(Path.Combine(root, "Relay.App", "Styles", "Theme.axaml"));
        XNamespace avalonia = "https://github.com/avaloniaui";
        var styles = theme.Descendants(avalonia + "Style").ToArray();
        XElement Style(string selector) => Assert.Single(styles,
            style => (string?)style.Attribute("Selector") == selector);
        XElement Transition(string selector) => Assert.Single(Style(selector)
            .Descendants(avalonia + "TransformOperationsTransition"));

        var press = Transition("Button.dynamic-push /template/ Grid#DynamicPushMovingFace");
        var release = Transition("Button.dynamic-push.dynamic-push-returning /template/ Grid#DynamicPushMovingFace");
        Assert.Equal("CubicEaseOut", (string?)press.Attribute("Easing"));
        Assert.Equal("BackEaseOut", (string?)release.Attribute("Easing"));
        Assert.True(TimeSpan.Parse((string)release.Attribute("Duration")!) >
                    TimeSpan.Parse((string)press.Attribute("Duration")!));
        Assert.True(TimeSpan.Parse((string)release.Attribute("Duration")!) < TimeSpan.FromMilliseconds(300));
        var down = Style("Button.dynamic-push.dynamic-push-down /template/ Grid#DynamicPushMovingFace");
        Assert.Contains(down.Elements(avalonia + "Setter"),
            setter => (string?)setter.Attribute("Property") == "RenderTransform"
                      && (string?)setter.Attribute("Value") == "translateY(5px)");

        var noAnimations = Style("Window.animations-disabled Button.dynamic-push /template/ Grid#DynamicPushMovingFace");
        Assert.Empty(noAnimations.Descendants(avalonia + "TransformOperationsTransition"));
        var noPush = Style("Window.dynamic-push-disabled Button.dynamic-push.dynamic-push-down /template/ Grid#DynamicPushMovingFace, Window.animations-disabled Button.dynamic-push.dynamic-push-down:not(:pressed) /template/ Grid#DynamicPushMovingFace");
        Assert.Contains(noPush.Elements(avalonia + "Setter"),
            setter => (string?)setter.Attribute("Property") == "RenderTransform"
                      && (string?)setter.Attribute("Value") == "translateY(0px)");

        foreach (var selector in new[] { "Button.dynamic-push", "Button.game-add-button" })
            Assert.Contains(Style(selector).Descendants(avalonia + "Grid"),
                grid => (string?)grid.Attribute(XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name")
                        == "DynamicPushMovingFace");
        Assert.DoesNotContain(styles, style =>
        {
            var selector = (string?)style.Attribute("Selector") ?? string.Empty;
            return selector.Contains("bag-card-active-button.dynamic-push") && selector.Contains("DynamicPushMovingFace")
                   || selector.Contains("game-add-button.dynamic-push.dynamic-push-down") && selector.Contains("DynamicPushMovingFace");
        });
    }

    private static void SetPressed(Button button, bool value) =>
        typeof(Button).GetProperty(nameof(Button.IsPressed))!.SetValue(button, value);
}
