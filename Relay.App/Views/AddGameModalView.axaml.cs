using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Relay.App.ViewModels;

namespace Relay.App.Views;

public sealed partial class AddGameModalView : UserControl
{
    public AddGameModalView() => InitializeComponent();

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsEffectivelyVisible)
                    GameNameInput.Focus();
            }, DispatcherPriority.Loaded);
        }
    }

    private void OnCatalogKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } viewModel || viewModel.CatalogSuggestions.Count == 0)
        {
            return;
        }

        if (e.Key is Key.Down or Key.Up)
        {
            var index = viewModel.CatalogSuggestions.IndexOf(viewModel.SelectedCatalogSuggestion!);
            index = Math.Clamp(index + (e.Key == Key.Down ? 1 : -1), 0, viewModel.CatalogSuggestions.Count - 1);
            viewModel.SelectedCatalogSuggestion = viewModel.CatalogSuggestions[index];
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && viewModel.SelectedCatalogSuggestion is { } suggestion)
        {
            viewModel.SelectCatalogGameCommand.Execute(suggestion.Game);
            e.Handled = true;
        }
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.IsDropTargetActive = true;
        }
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.IsDropTargetActive = false;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e) =>
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        viewModel.IsDropTargetActive = false;
        var droppedPaths = e.DataTransfer.TryGetFiles()?
            .Select(file => file.Path.LocalPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        if (droppedPaths is not { Length: > 0 })
        {
            return;
        }

        var selectedPath = droppedPaths.FirstOrDefault(Directory.Exists);
        if (selectedPath is not null)
        {
            await viewModel.SetGamePathAsync(selectedPath);
            e.Handled = true;
        }
        else
        {
            viewModel.AddGameValidationMessage = "Przeciągnij folder instalacji gry.";
        }
    }
}
