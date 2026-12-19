using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Relay.App.Controls;

public sealed class DialogTextDimmingLayer : Control
{
    public static readonly StyledProperty<Control?> TargetProperty =
        AvaloniaProperty.Register<DialogTextDimmingLayer, Control?>(nameof(Target));

    public Control? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    private const double CoreMargin = 3;
    private const double FeatherWidth = 12;
    private const int FeatherSteps = 10;
    private const double PeakOpacity = 0.45;

    // Nested layers stack to the peak opacity in the core and fade linearly-ish to zero at the outer edge.
    private static readonly IBrush Shade = new SolidColorBrush(Colors.Black,
        1 - Math.Pow(1 - PeakOpacity, 1.0 / FeatherSteps));

    private Control? _dialogFrame;
    private Rect[] _textBounds = [];
    private GeometryGroup[] _shadeLayers = [];

    public DialogTextDimmingLayer() => IsHitTestVisible = false;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LayoutUpdated += OnLayoutUpdated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LayoutUpdated -= OnLayoutUpdated;
        _dialogFrame = null;
        SetTextBounds([]);
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        if (_dialogFrame is null || _textBounds.Length == 0)
            return;

        using (context.PushClip(new RoundedRect(new Rect(Bounds.Size),
                   (_dialogFrame as Border)?.CornerRadius ?? default)))
            foreach (var layer in _shadeLayers)
                context.DrawGeometry(Shade, null, layer);
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (!IsEffectivelyVisible)
            return;

        _dialogFrame = Target ?? this.GetVisualParent()?.GetVisualChildren()
            .OfType<Border>().FirstOrDefault(border => border.Name == "DialogFrame");

        if (_dialogFrame is not null)
            SetTextBounds(_dialogFrame.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible && text.Bounds.Width > 0 && text.Bounds.Height > 0
                    && !IsInsideOwnSurface(text, _dialogFrame))
                .SelectMany(GetTextBounds).ToArray());
    }

    // Controls with their own background already keep text readable; shading beneath them leaks out as stray edges.
    private static bool IsInsideOwnSurface(Visual text, Visual dialogFrame)
    {
        for (var visual = text.GetVisualParent(); visual is not null && visual != dialogFrame; visual = visual.GetVisualParent())
            if (visual is Button or ComboBox or TextBox or Slider or NumericUpDown)
                return true;

        return false;
    }

    private IEnumerable<Rect> GetTextBounds(TextBlock text)
    {
        if (text.TransformToVisual(this) is not { } transform)
            yield break;

        var layout = text.TextLayout;
        var clip = new Rect(text.Bounds.Size);
        var scale = LayoutHelper.GetLayoutScale(text);
        var padding = LayoutHelper.RoundLayoutThickness(text.Padding, scale, scale);
        var top = padding.Top;
        if (layout.Height > clip.Height)
            top += text.VerticalAlignment switch
            {
                VerticalAlignment.Center => (clip.Height - layout.Height) / 2,
                VerticalAlignment.Bottom => clip.Height - layout.Height,
                _ => 0
            };

        foreach (var line in layout.TextLines)
        {
            var lineBounds = new Rect(padding.Left + line.Start, top, line.Width, line.Height).Intersect(clip);
            if (lineBounds.Width > 0 && lineBounds.Height > 0)
                yield return lineBounds.TransformToAABB(transform);

            top += line.Height;
        }
    }

    private void SetTextBounds(Rect[] bounds)
    {
        if (_textBounds.AsSpan().SequenceEqual(bounds))
            return;

        _textBounds = bounds;
        _shadeLayers = bounds.Length == 0 ? [] : new GeometryGroup[FeatherSteps];
        for (var step = 0; step < _shadeLayers.Length; step++)
        {
            var inflate = CoreMargin + FeatherWidth * (step + 1) / FeatherSteps;
            var layer = new GeometryGroup { FillRule = FillRule.NonZero };
            foreach (var rect in bounds)
                layer.Children.Add(new RectangleGeometry { Rect = rect.Inflate(inflate), RadiusX = 4 + inflate, RadiusY = 4 + inflate });
            _shadeLayers[step] = layer;
        }

        InvalidateVisual();
    }
}
