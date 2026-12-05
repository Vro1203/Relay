using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Relay.App.Controls;

public sealed class ScanPreviewRing : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<ScanPreviewRing, double>(nameof(Value));

    public static readonly StyledProperty<double> GlowOpacityProperty =
        AvaloniaProperty.Register<ScanPreviewRing, double>(nameof(GlowOpacity));

    public static readonly StyledProperty<Color> RingColorProperty =
        AvaloniaProperty.Register<ScanPreviewRing, Color>(nameof(RingColor), Color.FromArgb(0, 0, 0, 0));

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double GlowOpacity
    {
        get => GetValue(GlowOpacityProperty);
        set => SetValue(GlowOpacityProperty, value);
    }

    public Color RingColor
    {
        get => GetValue(RingColorProperty);
        set => SetValue(RingColorProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty
            || change.Property == GlowOpacityProperty
            || change.Property == RingColorProperty)
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0)
            return;

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = size * 0.39;
        var thickness = size * 0.065;
        var progressValue = double.IsFinite(Value) ? Math.Clamp(Value, 0, 100) : 0;
        var defaultPrimaryColor = progressValue >= 100
            ? Color.Parse("#FF3DE7FF")
            : progressValue >= 75
                ? Color.Parse("#FFFFC52E")
                : Color.Parse("#FFFF4F58");
        var defaultInnerColor = progressValue >= 100
            ? Color.Parse("#FF087CFF")
            : progressValue >= 75
                ? Color.Parse("#FFD7A200")
                : Color.Parse("#FFC62D38");
        var hasRingColor = RingColor.A > 0;
        var primaryColor = hasRingColor ? RingColor : defaultPrimaryColor;
        var innerColor = hasRingColor ? Darken(RingColor, 0.48) : defaultInnerColor;
        var glowColor = hasRingColor
            ? primaryColor
            : progressValue >= 100
                ? Color.FromRgb(3, 190, 255)
                : progressValue >= 75
                    ? Color.FromRgb(255, 197, 46)
                    : Color.FromRgb(255, 79, 88);
        var trackColor = hasRingColor
            ? Color.FromArgb(0x55, primaryColor.R, primaryColor.G, primaryColor.B)
            : Color.Parse("#704D5A66");
        context.DrawEllipse(null, new Pen(new SolidColorBrush(trackColor), thickness),
            center, radius, radius);

        var progress = double.IsFinite(Value) ? Math.Clamp(Value / 100, 0, 1) : 0;
        if (progress <= 0)
            return;

        var geometry = progress >= 1
            ? new EllipseGeometry(new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2))
            : RelayEngineDial.CreateProgressArc(center, radius, progress);
        var glow = double.IsFinite(GlowOpacity) ? Math.Clamp(GlowOpacity, 0, 1) : 0;
        for (var layer = 3; layer >= 1; layer--)
        {
            var alpha = (byte)(glow * (64 - layer * 10));
            context.DrawGeometry(null,
                new Pen(new SolidColorBrush(Color.FromArgb(
                    alpha,
                    glowColor.R,
                    glowColor.G,
                    glowColor.B)),
                    thickness + layer * size * 0.048), geometry);
        }

        context.DrawGeometry(null, new Pen(new SolidColorBrush(primaryColor), thickness), geometry);
        context.DrawGeometry(null, new Pen(new SolidColorBrush(innerColor), thickness * 0.38), geometry);
    }

    private static Color Darken(Color color, double factor) =>
        Color.FromArgb(
            color.A,
            (byte)(color.R * factor),
            (byte)(color.G * factor),
            (byte)(color.B * factor));
}
