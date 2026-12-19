using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Relay.App.Controls;

public sealed class ScrollBlurBoundaryConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not Rect bounds)
            return AvaloniaProperty.UnsetValue;

        var offset = parameter switch
        {
            "top-start" => -12,
            "top-end" => 8,
            "bottom-start" => -20,
            _ => 0
        };
        return new RelativePoint(0, Math.Max(0, bounds.Bottom + offset), RelativeUnit.Absolute);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ScrollCardBlurConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count != 10 || values[0] is not Vector offset ||
            values[1] is not Visual card || values[2] is not Control toolbar ||
            values[3] is not Visual viewport || values[4] is not double focusBlur ||
            values[6] is not Visual content || values[8] is not bool headerCollapsed ||
            !ScrollVisualCoordinates.TryGetTop(card, content, viewport, offset, out var cardTop) ||
            toolbar.TransformToVisual(viewport) is not { } toolbarTransform)
            return AvaloniaProperty.UnsetValue;

        var toolbarBottom = toolbarTransform.Transform(new Point(0, toolbar.Bounds.Height - 12)).Y;
        return new BlurEffect
        {
            Radius = CalculateRadius(cardTop, card.Bounds.Height, toolbarBottom, viewport.Bounds.Height, focusBlur, headerCollapsed)
        };
    }

    public static double CalculateRadius(double cardTop, double cardHeight, double toolbarBottom,
        double viewportHeight, double focusBlur, bool headerCollapsed)
    {
        var topBlur = headerCollapsed ? 5 * Math.Clamp((toolbarBottom + 60 - cardTop) / 60, 0, 1) : 0;
        var bottomBlur = 5 * Math.Clamp((cardTop + cardHeight - viewportHeight + 60) / 60, 0, 1);
        return Math.Max(focusBlur, Math.Max(topBlur, bottomBlur));
    }
}

public sealed class ScrollViewportEdgeBlurConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count != 8 || values[0] is not Vector offset ||
            values[1] is not Visual card || values[2] is not Visual content ||
            values[3] is not Visual viewport || values[6] is not Size extent ||
            values[7] is not Size viewportSize ||
            !ScrollVisualCoordinates.TryGetTop(card, content, viewport, offset, out var cardTop))
            return AvaloniaProperty.UnsetValue;

        return new BlurEffect
        {
            Radius = CalculateRadius(cardTop, card.Bounds.Height, viewportSize.Height, extent.Height, offset.Y)
        };
    }

    public static double CalculateRadius(double cardTop, double cardHeight, double viewportHeight,
        double extentHeight, double offset)
    {
        const double distance = ScrollViewportEdgeFadeConverter.FadeDistance;
        const double maxRadius = 1.5;
        var top = Math.Clamp((distance - cardTop) / distance, 0, 1)
                  * Math.Clamp(offset / distance, 0, 1);
        var bottom = Math.Clamp((cardTop + cardHeight - viewportHeight + distance) / distance, 0, 1)
                     * Math.Clamp((extentHeight - viewportHeight - offset) / distance, 0, 1);
        return maxRadius * Math.Max(top, bottom);
    }
}

public sealed class ScrollViewportEdgeFadeConverter : IMultiValueConverter
{
    public const double FadeDistance = 24;

    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count != 3 || values[0] is not Vector offset ||
            values[1] is not Size viewport || values[2] is not Size extent || viewport.Height <= 0)
            return AvaloniaProperty.UnsetValue;

        var topOpacity = 1 - Math.Clamp(offset.Y / FadeDistance, 0, 1);
        var bottomOpacity = 1 - Math.Clamp((extent.Height - viewport.Height - offset.Y) / FadeDistance, 0, 1);
        var fadeStop = Math.Min(FadeDistance / viewport.Height, 0.5);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb((byte)Math.Round(255 * topOpacity), 255, 255, 255), 0),
                new GradientStop(Colors.White, fadeStop),
                new GradientStop(Colors.White, 1 - fadeStop),
                new GradientStop(Color.FromArgb((byte)Math.Round(255 * bottomOpacity), 255, 255, 255), 1)
            ]
        };
    }
}

internal static class ScrollVisualCoordinates
{
    public static bool TryGetTop(Visual card, Visual content, Visual viewport, Vector offset, out double top)
    {
        if (content.GetVisualAncestors().OfType<ScrollContentPresenter>().FirstOrDefault() is not { } presenter ||
            card.TransformToVisual(content) is not { } cardTransform ||
            presenter.TransformToVisual(viewport) is not { } presenterTransform)
        {
            top = 0;
            return false;
        }

        // Offset changes before the presenter's scroll translation is arranged.
        top = cardTransform.Transform(new Point()).Y - offset.Y +
              presenterTransform.Transform(new Point()).Y;
        return true;
    }
}
