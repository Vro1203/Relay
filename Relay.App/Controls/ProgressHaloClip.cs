using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Relay.App.Controls;

public sealed class ProgressHaloClip : Decorator
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<ProgressHaloClip, double>(nameof(Value));

    public static readonly StyledProperty<bool> IsWorkingProperty =
        AvaloniaProperty.Register<ProgressHaloClip, bool>(nameof(IsWorking));

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public bool IsWorking
    {
        get => GetValue(IsWorkingProperty);
        set => SetValue(IsWorkingProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == IsWorkingProperty)
        {
            UpdateClip(Bounds.Size);
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        UpdateClip(finalSize);
        return result;
    }

    private void UpdateClip(Size size)
    {
        var progress = Math.Clamp(Value, 0, 100) / 100;
        if (!IsWorking || progress >= 1)
        {
            Clip = null;
            return;
        }

        var geometry = new PathGeometry { Figures = new PathFigures() };
        if (progress > 0 && size.Width > 0 && size.Height > 0)
        {
            var center = new Point(size.Width / 2, size.Height / 2);
            var radius = Math.Sqrt(size.Width * size.Width + size.Height * size.Height) / 2 + 1;
            var angle = progress * 2 * Math.PI - Math.PI / 2;
            geometry.Figures.Add(new PathFigure
            {
                StartPoint = center,
                IsClosed = true,
                IsFilled = true,
                Segments = new PathSegments
                {
                    new LineSegment { Point = new Point(center.X, center.Y - radius) },
                    new ArcSegment
                    {
                        Point = new Point(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius),
                        Size = new Size(radius, radius),
                        IsLargeArc = progress > 0.5,
                        SweepDirection = SweepDirection.Clockwise
                    }
                }
            });
        }

        Clip = geometry;
    }
}
