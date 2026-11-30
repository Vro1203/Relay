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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == GlowOpacityProperty)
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
        var primaryColor = progressValue >= 100
            ? Color.Parse("#FF3DE7FF")
            : progressValue >= 75
                ? Color.Parse("#FFFFC52E")
                : Color.Parse("#FFFF4F58");
        var innerColor = progressValue >= 100
            ? Color.Parse("#FF087CFF")
            : progressValue >= 75
                ? Color.Parse("#FFD7A200")
                : Color.Parse("#FFC62D38");
        var glowRgb = progressValue >= 100
            ? (byte)3
            : progressValue >= 75
                ? (byte)255
                : (byte)255;
        var glowGreen = progressValue >= 100
            ? (byte)190
            : progressValue >= 75
                ? (byte)197
                : (byte)79;
        var glowBlue = progressValue >= 100
            ? (byte)255
            : progressValue >= 75
                ? (byte)46
                : (byte)88;
        context.DrawEllipse(null, new Pen(new SolidColorBrush(Color.Parse("#704D5A66")), thickness),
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
                new Pen(new SolidColorBrush(Color.FromArgb(alpha, glowRgb, glowGreen, glowBlue)),
                    thickness + layer * size * 0.048), geometry);
        }

        context.DrawGeometry(null, new Pen(new SolidColorBrush(primaryColor), thickness), geometry);
        context.DrawGeometry(null, new Pen(new SolidColorBrush(innerColor), thickness * 0.38), geometry);
    }
}
