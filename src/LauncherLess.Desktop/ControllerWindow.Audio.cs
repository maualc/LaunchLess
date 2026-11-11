using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private bool _controllerAudioIntegrationInitialized;

    private void InitializeControllerAudioIntegration()
    {
        if (_controllerAudioIntegrationInitialized) return;
        _controllerAudioIntegrationInitialized = true;
        Activated += ControllerAudioWindow_Activated;
        Deactivated += ControllerAudioWindow_Deactivated;
        PreviewKeyDown += ControllerAudioWindow_PreviewKeyDown;
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(ControllerAudioWindow_PreviewMouseDown), true);
        Closed += ControllerAudioWindow_Closed;
        ScheduleControllerAudioFocusRefresh();
    }

    private void DisposeControllerAudioIntegration()
    {
        if (!_controllerAudioIntegrationInitialized) return;
        _controllerAudioIntegrationInitialized = false;
        Activated -= ControllerAudioWindow_Activated;
        Deactivated -= ControllerAudioWindow_Deactivated;
        PreviewKeyDown -= ControllerAudioWindow_PreviewKeyDown;
        RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(ControllerAudioWindow_PreviewMouseDown));
        Closed -= ControllerAudioWindow_Closed;
    }

    private void ControllerAudioWindow_Closed(object? sender, EventArgs e) => DisposeControllerAudioIntegration();
    private void ControllerAudioWindow_Activated(object? sender, EventArgs e) => ScheduleControllerAudioFocusRefresh();
    private void ControllerAudioWindow_Deactivated(object? sender, EventArgs e) => ScheduleControllerAudioFocusRefresh();

    private void ScheduleControllerAudioFocusRefresh()
    {
        if (!_controllerAudioIntegrationInitialized || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (!_controllerAudioIntegrationInitialized) return;
            var focused = Application.Current?.Windows.OfType<Window>().Any(window => window.IsVisible && window.IsActive) == true;
            _vm.Audio.SetApplicationFocused(focused);
        }));
    }

    private void ControllerAudioWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        for (var current = e.OriginalSource as DependencyObject; current is not null;
             current = current is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is ButtonBase or ComboBox or ListBoxItem)
            {
                _vm.Audio.PlayUiSound();
                return;
            }
        }
    }

    private void ControllerAudioWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.MediaPlayPause: _vm.Audio.PlayPause(); e.Handled = true; return;
            case Key.MediaStop: _vm.Audio.StopByUser(); e.Handled = true; return;
            case Key.MediaNextTrack: _vm.Audio.Next(); e.Handled = true; return;
            case Key.MediaPreviousTrack: _vm.Audio.Previous(); e.Handled = true; return;
        }
        if (e.Key is not (Key.Enter or Key.Space)) return;
        var focused = System.Windows.Input.Keyboard.FocusedElement as DependencyObject;
        for (var current = focused; current is not null;
             current = current is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is ButtonBase or ComboBox or ListBoxItem)
            {
                _vm.Audio.PlayUiSound();
                return;
            }
        }
    }
}
