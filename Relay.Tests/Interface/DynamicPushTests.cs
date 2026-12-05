using Avalonia.Controls;
using Relay.App.Controls;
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

    private static void SetPressed(Button button, bool value) =>
        typeof(Button).GetProperty(nameof(Button.IsPressed))!.SetValue(button, value);
}
