using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Relay.App.Controls;

public sealed class RelayEngineDial : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<RelayEngineDial, double>(nameof(Value));

    public static readonly StyledProperty<IBrush> RingBrushProperty =
        AvaloniaProperty.Register<RelayEngineDial, IBrush>(nameof(RingBrush), Brushes.Gray);

    public static readonly StyledProperty<double> HaloOpacityProperty =
        AvaloniaProperty.Register<RelayEngineDial, double>(nameof(HaloOpacity));
    public static readonly StyledProperty<double> ProgressHoloOpacityProperty =
        AvaloniaProperty.Register<RelayEngineDial, double>(nameof(ProgressHoloOpacity));
    public static readonly StyledProperty<bool> IsWorkingProperty =
        AvaloniaProperty.Register<RelayEngineDial, bool>(nameof(IsWorking));

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public IBrush RingBrush
    {
        get => GetValue(RingBrushProperty);
        set => SetValue(RingBrushProperty, value);
    }

    public double HaloOpacity
    {
        get => GetValue(HaloOpacityProperty);
        set => SetValue(HaloOpacityProperty, value);
    }
    public double ProgressHoloOpacity
    {
        get => GetValue(ProgressHoloOpacityProperty);
        set => SetValue(ProgressHoloOpacityProperty, value);
    }
    public bool IsWorking
    {
        get => GetValue(IsWorkingProperty);
        set => SetValue(IsWorkingProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == RingBrushProperty ||
            change.Property == HaloOpacityProperty || change.Property == ProgressHoloOpacityProperty ||
            change.Property == IsWorkingProperty)
        {
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var diameter = Math.Min(Bounds.Width, Bounds.Height);
        if (diameter <= 0)
        {
            return;
        }

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var scale = diameter / 56;
        var tickCount = 72;
        var progressTicks = (int)Math.Round(Math.Clamp(Value, 0, 100) / 100 * tickCount);
        var mutedPen = new Pen(new SolidColorBrush(Color.FromArgb(245, 178, 182, 186)), 1.15 * scale);
        var activePen = new Pen(RingBrush, 1.8 * scale);
        const double outerRadius = 24;
        const double innerRadius = 21;

        if (HaloOpacity > 0 && RingBrush is ISolidColorBrush solidBrush)
        {
            for (var index = 0; index < 9; index++)
            {
                var opacity = (byte)(Math.Clamp(HaloOpacity, 0, 1) * (68 - index * 7));
                var radius = (27.5 - index * 0.42) * scale;
                var glowPen = new Pen(
                    new SolidColorBrush(Color.FromArgb(opacity, solidBrush.Color.R, solidBrush.Color.G, solidBrush.Color.B)),
                    (2.8 - index * 0.18) * scale);
                var progress = Math.Clamp(Value, 0, 100) / 100;
                if (!IsWorking || progress >= 1)
                {
                    context.DrawEllipse(null, glowPen, center, radius, radius);
                }
                else if (progress > 0)
                {
                    context.DrawGeometry(null, glowPen, CreateProgressArc(center, radius, progress));
                }
            }
        }

        context.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(150, 178, 182, 186)), 0.9 * scale),
            center, 26 * scale, 26 * scale);

        for (var index = 0; index < tickCount; index++)
        {
            var angle = (index / (double)tickCount * Math.PI * 2) - Math.PI / 2;
            var longTick = index % 6 == 0;
            var startRadius = longTick ? 19 : innerRadius;
            var endRadius = longTick ? outerRadius + 1.5 : outerRadius;
            var start = new Point(center.X + Math.Cos(angle) * startRadius * scale,
                center.Y + Math.Sin(angle) * startRadius * scale);
            var end = new Point(center.X + Math.Cos(angle) * endRadius * scale,
                center.Y + Math.Sin(angle) * endRadius * scale);

            context.DrawLine(index < progressTicks ? activePen : mutedPen, start, end);
        }

        var progressRadius = 16.4 * scale;
        var trackPen = new Pen(new SolidColorBrush(Color.FromArgb(105, 178, 182, 186)), 2.7 * scale);
        context.DrawEllipse(null, trackPen, center, progressRadius, progressRadius);
        if (Value >= 100)
        {
            context.DrawEllipse(null, new Pen(RingBrush, 2.9 * scale), center, progressRadius, progressRadius);
        }
        else if (Value > 0)
        {
            var progressArc = CreateProgressArc(center, progressRadius, Math.Clamp(Value, 0, 100) / 100);
            context.DrawGeometry(null, new Pen(RingBrush, 2.9 * scale), progressArc);
        }

        if (ProgressHoloOpacity > 0)
        {
            if (RingBrush is ISolidColorBrush holoBrush)
            {
                var progress = Math.Clamp(Value, 0, 100) / 100;
                if (progress <= 0)
                {
                    // 0%: no working-progress Halo.
                }
                else
                {
                    var radii = new[]
                    {
                        (27.0, 0.96, 1.35),
                        (28.0, 0.72, 2.2),
                        (29.2, 0.42, 3.2),
                        (31.0, 0.20, 5.2)
                    };
                    foreach (var (radiusFactor, alphaFactor, thickness) in radii)
                    {
                        var radius = radiusFactor * scale;
                        var progressGlow = progress >= 1
                            ? CreateFullCircleGeometry(center, radius)
                            : CreateProgressArc(center, radius, progress);
                        var opacity = (byte)(Math.Clamp(ProgressHoloOpacity, 0, 1) * 255 * alphaFactor);
                        var glowPen = new Pen(
                            new SolidColorBrush(Color.FromArgb(
                                opacity,
                                holoBrush.Color.R,
                                holoBrush.Color.G,
                                holoBrush.Color.B)),
                            thickness * scale);
                        context.DrawGeometry(null, glowPen, progressGlow);
                    }
                }
            }

        }
    }

    internal static Geometry CreateProgressArc(Point center, double radius, double progress)
    {
        var startAngle = -Math.PI / 2;
        var sweepAngle = progress * Math.PI * 2;
        var start = new Point(
            center.X + Math.Cos(startAngle) * radius,
            center.Y + Math.Sin(startAngle) * radius);
        var end = new Point(
            center.X + Math.Cos(startAngle + sweepAngle) * radius,
            center.Y + Math.Sin(startAngle + sweepAngle) * radius);
        var figure = new PathFigure
        {
            StartPoint = start,
            IsClosed = false,
            Segments = new PathSegments
            {
                new ArcSegment
                {
                    Point = end,
                    Size = new Size(radius, radius),
                    IsLargeArc = progress > 0.5,
                    SweepDirection = SweepDirection.Clockwise
                }
            }
        };
        return new PathGeometry { Figures = new PathFigures { figure } };
    }

    private static Geometry CreateFullCircleGeometry(Point center, double radius)
    {
        var top = new Point(center.X, center.Y - radius);
        var bottom = new Point(center.X, center.Y + radius);
        var figure = new PathFigure
        {
            StartPoint = top,
            IsClosed = false,
            Segments = new PathSegments
            {
                new ArcSegment
                {
                    Point = bottom,
                    Size = new Size(radius, radius),
                    SweepDirection = SweepDirection.Clockwise
                },
                new ArcSegment
                {
                    Point = top,
                    Size = new Size(radius, radius),
                    SweepDirection = SweepDirection.Clockwise
                }
            }
        };
        return new PathGeometry { Figures = new PathFigures { figure } };
    }
}
