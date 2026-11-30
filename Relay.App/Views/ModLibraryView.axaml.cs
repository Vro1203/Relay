using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Relay.App.ViewModels;

namespace Relay.App.Views;

public sealed partial class ModLibraryView : UserControl
{
    public ModLibraryView() => InitializeComponent();

    private void OnModOptionsClosed(object? sender, EventArgs e)
    {
        if (sender is Popup { DataContext: ModCardViewModel mod } &&
            DataContext is MainWindowViewModel viewModel)
        {
            viewModel.CloseModOptions(mod);
        }
    }
}
