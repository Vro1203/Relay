using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Relay.App.ViewModels;

namespace Relay.App.Views;

public sealed partial class AddModModalView : UserControl
{
    public AddModModalView() => InitializeComponent();

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.TryGetFiles()?.Any() == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        if (ViewModel is not null)
        {
            ViewModel.IsDropTargetActive = e.DragEffects == DragDropEffects.Copy;
        }

        e.Handled = true;
    }

    private void OnDragLeave(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            ViewModel.IsDropTargetActive = false;
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not null)
        {
            foreach (var item in e.DataTransfer.TryGetFiles() ?? [])
            {
                var path = item.Path.IsFile ? item.Path.LocalPath : item.Path.ToString();
                ViewModel.QueueModArchive(path);
            }
        }
        if (ViewModel is not null)
        {
            ViewModel.IsDropTargetActive = false;
        }

        e.Handled = true;
    }
}
