using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Relay.App.ViewModels;

namespace Relay.App.Views;

public sealed partial class ModLibraryView : UserControl
{
    public ModLibraryView() => InitializeComponent();

    private void OnModReverifyPointerEntered(object? sender, PointerEventArgs e) =>
        SetReverifyLabelHovered(ModReverifyHost, true);

    private void OnModReverifyPointerExited(object? sender, PointerEventArgs e) =>
        SetReverifyLabelHovered(ModReverifyHost, false);

    private void OnModScanPointerEntered(object? sender, PointerEventArgs e) =>
        SetReverifyLabelHovered(ModScanHost, true);

    private void OnModScanPointerExited(object? sender, PointerEventArgs e) =>
        SetReverifyLabelHovered(ModScanHost, false);

    private void OnModSortPointerEntered(object? sender, PointerEventArgs e) =>
        SetReverifyLabelHovered(ModSortHost, true);

    private void OnModSortPointerExited(object? sender, PointerEventArgs e) =>
        SetReverifyLabelHovered(ModSortHost, false);

    private static void SetReverifyLabelHovered(Grid host, bool hovered)
    {
        if (hovered)
            host.Classes.Add("mod-reverify-hovered");
        else
            host.Classes.Remove("mod-reverify-hovered");
    }

    private void OnModOptionsClosed(object? sender, EventArgs e)
    {
        if (sender is Popup { DataContext: ModCardViewModel mod } &&
            DataContext is MainWindowViewModel viewModel)
        {
            viewModel.CloseModOptions(mod);
        }
    }

    private void OnBagOptionsClosed(object? sender, EventArgs e)
    {
        if (sender is Popup { DataContext: BagCardViewModel bag } &&
            DataContext is MainWindowViewModel viewModel)
        {
            viewModel.CloseBagOptions(bag);
        }
    }
}
