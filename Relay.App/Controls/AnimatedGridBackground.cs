using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Relay.App.Controls;

public sealed class AnimatedGridBackground : Control
{
    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<AnimatedGridBackground, CornerRadius>(nameof(CornerRadius));

    public static readonly StyledProperty<bool> AnimationsEnabledProperty =
        AvaloniaProperty.Register<AnimatedGridBackground, bool>(nameof(AnimationsEnabled), true);

    private const double CellSize = 46;
    private const double PixelsPerSecond = 6;
    // Layered strokes from a wide soft bloom to a hot core give each line neon depth.
    private static readonly Pen[] NeonLayers =
    [
        new(new SolidColorBrush(Color.Parse("#22FF5000")), 10),
        new(new SolidColorBrush(Color.Parse("#48FF6200")), 5),
        new(new SolidColorBrush(Color.Parse("#A6FF7108")), 2.4),
        new(new SolidColorBrush(Color.Parse("#FFFF8418")), 1.3),
        new(new SolidColorBrush(Color.Parse("#FFFFB45C")), 0.6)
    ];
    private static readonly RadialGradientBrush CornerGlow = new()
    {
        Center = new RelativePoint(0, 0, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0, 0, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.64, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.72, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.Parse("#70FF7208"), 0),
            new GradientStop(Color.Parse("#26E65E06"), 0.4),
            new GradientStop(Colors.Transparent, 1)
        ]
    };
    private static readonly LinearGradientBrush Fade = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.Parse("#00000000"), 0),
            new GradientStop(Color.Parse("#30000000"), 0.2),
            new GradientStop(Color.Parse("#A0000000"), 0.47),
            new GradientStop(Color.Parse("#E3000000"), 0.76),
            new GradientStop(Colors.Black, 0.97)
        ]
    };

    private readonly Action<TimeSpan> _advanceFrame;
    private bool _framePending;
    private double _phase;

    static AnimatedGridBackground() =>
        AffectsRender<AnimatedGridBackground>(CornerRadiusProperty, AnimationsEnabledProperty);

    public AnimatedGridBackground() => _advanceFrame = AdvanceFrame;

    public CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public bool AnimationsEnabled
    {
        get => GetValue(AnimationsEnabledProperty);
        set => SetValue(AnimationsEnabledProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        using (context.PushClip(new RoundedRect(bounds, CornerRadius)))
        {
            context.FillRectangle(Brushes.Black, bounds);
            context.FillRectangle(CornerGlow, bounds);
            foreach (var layer in NeonLayers)
                DrawGrid(context, bounds, layer);
            context.FillRectangle(Fade, bounds);
        }

        if (!_framePending && AnimationsEnabled && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is { } root)
        {
            _framePending = true;
            root.RequestAnimationFrame(_advanceFrame);
        }
    }

    private void DrawGrid(DrawingContext context, Rect bounds, Pen pen)
    {
        // Keep a line just outside each edge so its antialiased stroke wraps without a seam.
        for (var x = -_phase; x <= bounds.Width + pen.Thickness; x += CellSize)
            context.DrawLine(pen, new Point(x, 0), new Point(x, bounds.Height));
        for (var y = -_phase; y <= bounds.Height + pen.Thickness; y += CellSize)
            context.DrawLine(pen, new Point(0, y), new Point(bounds.Width, y));
    }

    private void AdvanceFrame(TimeSpan timestamp)
    {
        _framePending = false;
        if (!AnimationsEnabled || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is null)
            return;

        _phase = timestamp.TotalSeconds * PixelsPerSecond % CellSize;
        InvalidateVisual();
    }
}
