using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;

namespace Relay.App.Controls;

public sealed class RoundedButtonFocusAdornerTemplate : FuncTemplate<Control>
{
    public RoundedButtonFocusAdornerTemplate()
        : base(() => new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = new SolidColorBrush(Color.Parse("#FFFFA327")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            IsHitTestVisible = false
        })
    {
    }
}
