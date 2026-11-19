using System.Diagnostics;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services.Media;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    // A focus change counts as moving only right after a direction was pressed; focus set by the screen itself stays silent.
    private static readonly TimeSpan DirectionalSoundWindow = TimeSpan.FromMilliseconds(300);
    private bool _controllerAudioIntegrationInitialized;
    private long _lastDirectionalInput;

    private void InitializeControllerAudioIntegration()
    {
        if (_controllerAudioIntegrationInitialized) return;
        _controllerAudioIntegrationInitialized = true;
        Activated += ControllerAudioWindow_Activated;
        Deactivated += ControllerAudioWindow_Deactivated;
        PreviewKeyDown += ControllerAudioWindow_PreviewKeyDown;
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ControllerAudioWindow_Click), true);
        AddHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ControllerAudioWindow_GotKeyboardFocus), true);
        AddHandler(System.Windows.Input.Keyboard.PreviewKeyDownEvent, new KeyEventHandler(ControllerAudioWindow_DirectionKey), true);
        Closed += ControllerAudioWindow_Closed;
        ScheduleControllerAudioFocusRefresh();
        _vm.Audio.EnterConsole();
    }

    private void DisposeControllerAudioIntegration()
    {
        if (!_controllerAudioIntegrationInitialized) return;
        _controllerAudioIntegrationInitialized = false;
        Activated -= ControllerAudioWindow_Activated;
        Deactivated -= ControllerAudioWindow_Deactivated;
        PreviewKeyDown -= ControllerAudioWindow_PreviewKeyDown;
        RemoveHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ControllerAudioWindow_Click));
        RemoveHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ControllerAudioWindow_GotKeyboardFocus));
        RemoveHandler(System.Windows.Input.Keyboard.PreviewKeyDownEvent, new KeyEventHandler(ControllerAudioWindow_DirectionKey));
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

    private void PlayConsoleSound(UiSound sound) => _vm.Audio.PlayUiSound(sound);

    private void MarkDirectionalInput() => _lastDirectionalInput = Stopwatch.GetTimestamp();

    // Every button, toggle and card press (mouse, keyboard or pad) confirms; a key of the on-screen keyboard taps instead,
    // and choosing a profile has its own sound, so it does not confirm on top of it.
    private void ControllerAudioWindow_Click(object sender, RoutedEventArgs e)
    {
        for (var current = e.OriginalSource as DependencyObject; current is not null;
             current = current is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is ConsoleVirtualKeyboard) { PlayConsoleSound(UiSound.Key); return; }
            if (current is FrameworkElement { Tag: string tag } && tag.StartsWith("quick-profile-card:", StringComparison.Ordinal)) return;
        }
        PlayConsoleSound(UiSound.Confirm);
    }

    private void ControllerAudioWindow_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(e.OldFocus, e.NewFocus) || _lastDirectionalInput == 0
            || Stopwatch.GetElapsedTime(_lastDirectionalInput) > DirectionalSoundWindow) return;
        PlayConsoleSound(UiSound.Navigate);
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
    }

    // Seen even when Console's own key handling already took the key.
    private void ControllerAudioWindow_DirectionKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Tab) MarkDirectionalInput();
    }
}
