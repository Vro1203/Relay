using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Relay.App.Controls;

public static class DynamicPush
{
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<Button, bool>("Enabled", typeof(DynamicPush));

    private static readonly AttachedProperty<PressState?> StateProperty =
        AvaloniaProperty.RegisterAttached<Button, PressState?>("State", typeof(DynamicPush));

    static DynamicPush()
    {
        EnabledProperty.Changed.AddClassHandler<Button>((button, args) =>
        {
            button.GetValue(StateProperty)?.Dispose();
            button.SetValue(StateProperty, button.GetValue(EnabledProperty) ? new PressState(button) : null);
        });
    }

    public static void SetEnabled(Button button, bool value) => button.SetValue(EnabledProperty, value);

    public static bool GetEnabled(Button button) => button.GetValue(EnabledProperty);

    private sealed class PressState : IDisposable
    {
        private readonly Button _button;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(120) };

        public PressState(Button button)
        {
            _button = button;
            _timer.Tick += OnTimerTick;
            _button.PropertyChanged += OnPropertyChanged;
            _button.DetachedFromVisualTree += OnDetached;
            Update();
        }

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == Button.IsPressedProperty)
                Update();
        }

        private void Update()
        {
            _timer.Stop();
            if (_button.IsPressed)
            {
                _button.Classes.Remove("dynamic-push-returning");
                _button.Classes.Add("dynamic-push-down");
            }
            else if (_button.Classes.Contains("dynamic-push-down"))
                _timer.Start();
        }

        private void OnTimerTick(object? sender, EventArgs args)
        {
            _timer.Stop();
            _button.Classes.Add("dynamic-push-returning");
            _button.Classes.Remove("dynamic-push-down");
        }

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs args)
        {
            _timer.Stop();
            _button.Classes.Remove("dynamic-push-down");
            _button.Classes.Remove("dynamic-push-returning");
        }

        public void Dispose()
        {
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
            _button.PropertyChanged -= OnPropertyChanged;
            _button.DetachedFromVisualTree -= OnDetached;
            _button.Classes.Remove("dynamic-push-down");
            _button.Classes.Remove("dynamic-push-returning");
        }
    }
}
