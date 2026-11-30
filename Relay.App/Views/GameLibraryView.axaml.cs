using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Controls.Primitives;
using Relay.App.ViewModels;

namespace Relay.App.Views;

public sealed partial class GameLibraryView : UserControl
{
    public GameLibraryView() => InitializeComponent();

    private void OnGameOptionsClosed(object? sender, EventArgs e)
    {
        if (sender is Popup { DataContext: GameCardViewModel game } &&
            DataContext is MainWindowViewModel viewModel &&
            viewModel.IsGameOptionsOpen && ReferenceEquals(viewModel.SelectedGame, game))
        {
            viewModel.CloseGameOptionsCommand.Execute(null);
        }
    }

    private void OnGameCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: GameCardViewModel game } card ||
            !e.GetCurrentPoint(card).Properties.IsRightButtonPressed)
        {
            return;
        }

        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.ToggleGameOptionsCommand.Execute(game);
            e.Handled = true;
        }
    }
}
