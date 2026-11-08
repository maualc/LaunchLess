using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LauncherLess.Desktop.Presentation;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private Grid? _entryOverlay;
    private ConsoleEntryAnimation? _entryAnimation;
    private ConsoleAmbientBackground? _entryBackground;
    private TaskCompletionSource? _entryCompletion;

    private Task PlayEntryAnimationAsync()
    {
        if (_closed || !_accessibilitySettings.EntryAnimation || !MotionEnabled) return Task.CompletedTask;
        _entryCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _entryOverlay = new Grid { Background = Brushes.Black };
        _entryBackground = new ConsoleAmbientBackground
        {
            StyleId = _ambientStyle,
            ParticleDensity = _ambientVisual.ParticleDensity
        };
        _entryAnimation = new ConsoleEntryAnimation();
        _entryAnimation.Completed += (_, _) => _entryCompletion?.TrySetResult();
        _entryOverlay.Children.Add(_entryBackground);
        _entryOverlay.Children.Add(_entryAnimation);
        Panel.SetZIndex(_entryOverlay, int.MaxValue);
        _root.Children.Add(_entryOverlay);
        _entryBackground.SetPlaybackEnabled(_accessibilitySettings.AnimateBackground);
        _entryAnimation.Play();
        return _entryCompletion.Task;
    }

    private void FinishEntryAnimation()
    {
        _entryAnimation?.Dispose();
        _entryBackground?.Dispose();
        if (_entryOverlay is not null) _root.Children.Remove(_entryOverlay);
        _entryOverlay = null;
        _entryAnimation = null;
        _entryBackground = null;
        _entryCompletion?.TrySetResult();
        _entryCompletion = null;
    }
}
