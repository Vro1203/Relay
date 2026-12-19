using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Relay.App.Views;

public sealed partial class BagModalView : UserControl
{
    public BagModalView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsEffectivelyVisible)
                    BagNameInput.Focus();
            }, DispatcherPriority.Loaded);
        }
    }
}
