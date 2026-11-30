using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Relay.App.Controls;

public sealed class CompletionCheck : Control
{
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<CompletionCheck, double>(nameof(Progress));

    public static readonly StyledProperty<IBrush> StrokeProperty =
        AvaloniaProperty.Register<CompletionCheck, IBrush>(nameof(Stroke), Brushes.LightGreen);

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public IBrush Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ProgressProperty || change.Property == StrokeProperty)
        {
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var progress = Math.Clamp(Progress, 0, 1);
        if (progress <= 0)
        {
            return;
        }

        var scale = Math.Min(Bounds.Width, Bounds.Height) / 64;
        var start = new Point(Bounds.Width * 0.21, Bounds.Height * 0.52);
        var bend = new Point(Bounds.Width * 0.42, Bounds.Height * 0.72);
        var end = new Point(Bounds.Width * 0.81, Bounds.Height * 0.29);
        var firstLength = Distance(start, bend);
        var secondLength = Distance(bend, end);
        var drawnLength = progress * (firstLength + secondLength);
        var pen = new Pen(Stroke, 5 * scale);

        if (drawnLength <= firstLength)
        {
            context.DrawLine(pen, start, Interpolate(start, bend, drawnLength / firstLength));
            return;
        }

        context.DrawLine(pen, start, bend);
        context.DrawLine(pen, bend, Interpolate(bend, end, (drawnLength - firstLength) / secondLength));
    }

    private static double Distance(Point first, Point second) =>
        Math.Sqrt(Math.Pow(second.X - first.X, 2) + Math.Pow(second.Y - first.Y, 2));

    private static Point Interpolate(Point first, Point second, double amount) =>
        new(first.X + (second.X - first.X) * amount, first.Y + (second.Y - first.Y) * amount);
}
