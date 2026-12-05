using Avalonia.Controls;
using Avalonia.Input;
using Relay.App.ViewModels;

namespace Relay.App.Views;

public sealed partial class MainWindow : Window
{
    private CancellationTokenSource? _naviCloseDelay;
    private readonly CancellationTokenSource _bannerCancellation = new();

    public MainWindow() => InitializeComponent();

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ViewModel?.LoadGameBanners(_bannerCancellation.Token);
        ViewModel?.StartRunningGameMonitor();
    }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel?.StopRunningGameMonitor();
        ViewModel?.StopModScanMonitor();
        ViewModel?.StopBackgroundVerification();
        ViewModel?.StopGameArtwork();
        _bannerCancellation.Cancel();
        _bannerCancellation.Dispose();
        base.OnClosed(e);
    }

    private void OnWindowChromePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnMinimizeWindow(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnToggleWindowState(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindow(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Close();

    private void OnNaviPointerEntered(object? sender, PointerEventArgs e)
    {
        _naviCloseDelay?.Cancel();
        _naviCloseDelay = null;
        ViewModel?.SetNaviExpanded(true);
    }

    private async void OnNaviPointerExited(object? sender, PointerEventArgs e)
    {
        var closeDelay = new CancellationTokenSource();
        _naviCloseDelay?.Cancel();
        _naviCloseDelay = closeDelay;

        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(120), closeDelay.Token);
            if (ReferenceEquals(_naviCloseDelay, closeDelay))
            {
                _naviCloseDelay = null;
                ViewModel?.SetNaviExpanded(false);
            }
        }
        catch (OperationCanceledException) when (closeDelay.IsCancellationRequested)
        {
        }
        finally
        {
            closeDelay.Dispose();
        }
    }

    private void OnEnginePointerEntered(object? sender, PointerEventArgs e) =>
        ViewModel?.SetEngineHovered(true);

    private void OnEnginePointerExited(object? sender, PointerEventArgs e) =>
        ViewModel?.SetEngineHovered(false);

    private void OnEngineDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel?.RunEngineDemoCommand.CanExecute(null) == true)
        {
            ViewModel.RunEngineDemoCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnNotificationsButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ViewModel?.SetNotificationsOpen(!NotificationsPopup.IsOpen);
    }

    private void OnNotificationsPopupClosed(object? sender, EventArgs e)
    {
        ViewModel?.SetNotificationsOpen(false);
        NotificationsPopup.IsOpen = false;
    }

    private void OnDeploymentRecoveryButtonClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        var command = ViewModel?.OpenDeploymentRecoveryConfirmationCommand;
        if (command?.CanExecute(null) != true)
            return;

        command.Execute(null);
        e.Handled = true;
    }
}
