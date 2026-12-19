using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System.ComponentModel;
using Relay.App.ViewModels;

namespace Relay.App.Views;

public sealed partial class MainWindow : Window
{
    private CancellationTokenSource? _naviCloseDelay;
    private readonly CancellationTokenSource _bannerCancellation = new();
    private readonly CancellationTokenSource _startupCancellation = new();
    private MainWindowViewModel? _observedViewModel;
    private RelayModal _lastObservedModal;
    private IInputElement? _modalReturnFocus;
    private Bitmap? _originalAmbientCloudTexture;
    private RenderTargetBitmap? _cachedAmbientCloudTexture;
    private PixelSize _ambientCloudCachePixelSize;
    private double _ambientCloudCacheScaling;
    private bool _ambientCloudCacheScheduled;
    private bool _ambientCloudCacheActive;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnMainWindowDataContextChanged;
        DeleteGameConfirmation.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (DeleteGameConfirmation.IsEffectivelyVisible)
                        CancelDeleteGameButton.Focus();
                }, DispatcherPriority.Loaded);
            }
        };
    }

    private void OnMainWindowDataContextChanged(object? sender, EventArgs e)
    {
        if (_observedViewModel is not null)
            _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _observedViewModel = DataContext as MainWindowViewModel;
        _lastObservedModal = _observedViewModel?.CurrentModal ?? RelayModal.None;
        if (_observedViewModel is not null)
            _observedViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainWindowViewModel.CurrentModal)
            || sender is not MainWindowViewModel viewModel)
        {
            return;
        }

        var currentModal = viewModel.CurrentModal;
        if (_lastObservedModal == RelayModal.None && currentModal != RelayModal.None)
        {
            _modalReturnFocus = FocusManager?.GetFocusedElement();
        }
        else if (_lastObservedModal != RelayModal.None && currentModal == RelayModal.None)
        {
            var returnFocus = _modalReturnFocus;
            _modalReturnFocus = null;
            if (returnFocus is Control control)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (control.IsEffectivelyVisible && control.IsEffectivelyEnabled)
                        control.Focus();
                }, DispatcherPriority.Loaded);
            }
        }

        _lastObservedModal = currentModal;
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _ambientCloudCacheActive = true;
        _originalAmbientCloudTexture = AmbientCloudTexture.Source as Bitmap
            ?? throw new InvalidOperationException("The ambient cloud texture is not a bitmap.");
        AmbientCloudTexture.SizeChanged += (_, _) => ScheduleAmbientCloudTextureCache();
        ScalingChanged += (_, _) => ScheduleAmbientCloudTextureCache();
        ScheduleAmbientCloudTextureCache();
        ViewModel?.LoadGameBanners(_bannerCancellation.Token);
        ViewModel?.StartRunningGameMonitor();
    }

    private void ScheduleAmbientCloudTextureCache()
    {
        if (!_ambientCloudCacheActive || _ambientCloudCacheScheduled)
            return;

        _ambientCloudCacheScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _ambientCloudCacheScheduled = false;
            if (_ambientCloudCacheActive)
                CacheAmbientCloudTexture();
        }, DispatcherPriority.Render);
    }

    private void CacheAmbientCloudTexture()
    {
        if (_originalAmbientCloudTexture is not { } source
            || AmbientCloudTexture.Bounds.Width <= 0
            || AmbientCloudTexture.Bounds.Height <= 0
            || RenderScaling <= 0)
        {
            return;
        }

        var fillScale = Math.Max(
            AmbientCloudTexture.Bounds.Width / source.Size.Width,
            AmbientCloudTexture.Bounds.Height / source.Size.Height);
        var logicalSize = source.Size * fillScale;
        var pixelSize = new PixelSize(
            (int)Math.Ceiling(logicalSize.Width * RenderScaling),
            (int)Math.Ceiling(logicalSize.Height * RenderScaling));
        if (_cachedAmbientCloudTexture is not null
            && _ambientCloudCachePixelSize == pixelSize
            && Math.Abs(_ambientCloudCacheScaling - RenderScaling) < 0.001)
        {
            return;
        }

        var cachedTexture = new RenderTargetBitmap(
            pixelSize,
            new Vector(96 * RenderScaling, 96 * RenderScaling));
        using (var context = cachedTexture.CreateDrawingContext())
        {
            context.DrawImage(source, new Rect(source.Size), new Rect(logicalSize));
        }

        var previousTexture = _cachedAmbientCloudTexture;
        _cachedAmbientCloudTexture = cachedTexture;
        _ambientCloudCachePixelSize = pixelSize;
        _ambientCloudCacheScaling = RenderScaling;
        AmbientCloudTexture.Source = cachedTexture;
        previousTexture?.Dispose();
    }

    protected override void OnClosed(EventArgs e)
    {
        _ambientCloudCacheActive = false;
        AmbientCloudTexture.Source = _originalAmbientCloudTexture;
        _cachedAmbientCloudTexture?.Dispose();
        _cachedAmbientCloudTexture = null;
        if (_observedViewModel is not null)
            _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        DataContextChanged -= OnMainWindowDataContextChanged;
        ViewModel?.StopRunningGameMonitor();
        ViewModel?.StopModScanMonitor();
        ViewModel?.StopBackgroundVerification();
        ViewModel?.StopGameArtwork();
        _bannerCancellation.Cancel();
        _startupCancellation.Cancel();
        _bannerCancellation.Dispose();
        _startupCancellation.Dispose();
        base.OnClosed(e);
    }

    public void ShowInitializationError(string message)
    {
        StartupErrorDetails.Text = message;
        StartupError.IsVisible = true;
    }

    public CancellationToken StartupToken => _startupCancellation.Token;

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

    private void OnCloseAfterError(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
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
