using System.Diagnostics;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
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
    private HwndSource? _controllerAudioHwndSource;
    private long _lastDirectionalInput;

    private void InitializeControllerAudioIntegration()
    {
        if (_controllerAudioIntegrationInitialized) return;
        _controllerAudioIntegrationInitialized = true;
        _vm.Audio.SetApplicationFocusProbe(ApplicationAudioFocus.IsApplicationFocused);
        Activated += ControllerAudioWindow_Activated;
        Deactivated += ControllerAudioWindow_Deactivated;
        StateChanged += ControllerAudioWindow_StateChanged;
        IsVisibleChanged += ControllerAudioWindow_IsVisibleChanged;
        SourceInitialized += ControllerAudioWindow_SourceInitialized;
        AttachControllerAudioHwndHook();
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
        StateChanged -= ControllerAudioWindow_StateChanged;
        IsVisibleChanged -= ControllerAudioWindow_IsVisibleChanged;
        SourceInitialized -= ControllerAudioWindow_SourceInitialized;
        if (_controllerAudioHwndSource is not null)
        {
            _controllerAudioHwndSource.RemoveHook(ControllerAudioWindow_WndProc);
            _controllerAudioHwndSource = null;
        }
        PreviewKeyDown -= ControllerAudioWindow_PreviewKeyDown;
        RemoveHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ControllerAudioWindow_Click));
        RemoveHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ControllerAudioWindow_GotKeyboardFocus));
        RemoveHandler(System.Windows.Input.Keyboard.PreviewKeyDownEvent, new KeyEventHandler(ControllerAudioWindow_DirectionKey));
        Closed -= ControllerAudioWindow_Closed;
    }

    private void AttachControllerAudioHwndHook()
    {
        if (_controllerAudioHwndSource is not null) return;
        if (PresentationSource.FromVisual(this) is not HwndSource source) return;
        _controllerAudioHwndSource = source;
        source.AddHook(ControllerAudioWindow_WndProc);
    }

    private void ControllerAudioWindow_SourceInitialized(object? sender, EventArgs e) => AttachControllerAudioHwndHook();

    private IntPtr ControllerAudioWindow_WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == ApplicationAudioFocus.WmActivateApp && _controllerAudioIntegrationInitialized)
        {
            if (wParam == IntPtr.Zero) _vm.Audio.SetApplicationFocused(false);
            ScheduleControllerAudioFocusRefresh();
        }
        return IntPtr.Zero;
    }

    private void ControllerAudioWindow_Closed(object? sender, EventArgs e) => DisposeControllerAudioIntegration();
    private void ControllerAudioWindow_Activated(object? sender, EventArgs e) => ScheduleControllerAudioFocusRefresh();

    private void ControllerAudioWindow_Deactivated(object? sender, EventArgs e)
    {
        if (!ApplicationAudioFocus.IsProcessForeground()) _vm.Audio.SetApplicationFocused(false);
        ScheduleControllerAudioFocusRefresh();
    }

    private void ControllerAudioWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && !ApplicationAudioFocus.IsApplicationFocused())
            _vm.Audio.SetApplicationFocused(false);
        ScheduleControllerAudioFocusRefresh();
    }

    private void ControllerAudioWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible && !ApplicationAudioFocus.IsApplicationFocused())
            _vm.Audio.SetApplicationFocused(false);
        ScheduleControllerAudioFocusRefresh();
    }

    private void ScheduleControllerAudioFocusRefresh()
    {
        if (!_controllerAudioIntegrationInitialized || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (!_controllerAudioIntegrationInitialized) return;
            _vm.Audio.SetApplicationFocused(ApplicationAudioFocus.IsApplicationFocused());
        }));
    }

    // Back, cancel and close buttons sound like going back instead of confirming.
    private static readonly HashSet<string> BackSoundLabels = new(StringComparer.Ordinal)
    {
        "Volver", "Back", "Atrás", "Cancel", "Cancelar", "Close", "Cerrar", "ConsoleMediaConfirmCancel"
    };
    // A button with its own press sound in place of confirm (back, cancel, a section of the navigation bar).
    private static readonly DependencyProperty ClickSoundProperty =
        DependencyProperty.RegisterAttached("ClickSound", typeof(UiSound?), typeof(ControllerWindow), new PropertyMetadata(null));
    // A back button whose action is Back() would otherwise sound twice for one press.
    private static readonly TimeSpan BackSoundRepeatWindow = TimeSpan.FromMilliseconds(150);
    private long _lastBackSound;

    private static void SetClickSound(DependencyObject button, UiSound sound) => button.SetValue(ClickSoundProperty, sound);

    private void PlayConsoleSound(UiSound sound)
    {
        if (sound == UiSound.Back)
        {
            if (_lastBackSound != 0 && Stopwatch.GetElapsedTime(_lastBackSound) < BackSoundRepeatWindow) return;
            _lastBackSound = Stopwatch.GetTimestamp();
        }
        _vm.Audio.PlayUiSound(sound);
    }

    private void MarkDirectionalInput() => _lastDirectionalInput = Stopwatch.GetTimestamp();

    // Every button, toggle and card press (mouse, keyboard or pad) confirms, except back, cancel and section buttons; a key of the on-screen keyboard taps instead,
    // and choosing a profile has its own sound, so it does not confirm on top of it.
    private void ControllerAudioWindow_Click(object sender, RoutedEventArgs e)
    {
        for (var current = e.OriginalSource as DependencyObject; current is not null;
             current = current is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is ConsoleVirtualKeyboard) { PlayConsoleSound(UiSound.Key); return; }
            if (current is FrameworkElement { Tag: string tag } && tag.StartsWith("quick-profile-card:", StringComparison.Ordinal)) return;
            if (current.GetValue(ClickSoundProperty) is UiSound own) { PlayConsoleSound(own); return; }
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
