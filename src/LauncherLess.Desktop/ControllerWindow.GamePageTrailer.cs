using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

// The trailer of the page of a game does not play in a box of its own: a few seconds after the page has opened, once it has
// something to show, it takes the place of the title in the top-left corner, small, and the page below makes room for it.
public sealed partial class ControllerWindow
{
    private const int GameTrailerDelayMilliseconds = 3000;
    private const int GameTrailerRevealMilliseconds = 400;

    private readonly DispatcherTimer _gameTrailerTimer = new() { Interval = TimeSpan.FromMilliseconds(GameTrailerDelayMilliseconds) };
    private bool _gameTrailerTimerWired;
    private Grid? _gameSlot;
    private FrameworkElement? _gameIdentity;
    private TextBlock? _gameMetaTitle;
    private double _gameVideoHeight;
    private bool _gameTrailerReady, _gameTrailerDelayElapsed, _gameTrailerRevealed;

    private void StartGameTrailerTimer()
    {
        if (!_gameTrailerTimerWired)
        {
            _gameTrailerTimerWired = true;
            _gameTrailerTimer.Tick += (_, _) =>
            {
                _gameTrailerTimer.Stop();
                _gameTrailerDelayElapsed = true;
                TryRevealGameTrailer();
            };
        }
        _gameTrailerTimer.Stop();
        _gameTrailerReady = false;
        _gameTrailerDelayElapsed = false;
        _gameTrailerRevealed = false;
        _gameTrailerTimer.Start();
    }

    // The trailer has put its first picture in the corner box (or the embedded player has started).
    private void NoteGameTrailerReady(bool ready)
    {
        if (!GamePageActive) return;
        _gameTrailerReady = ready;
        if (ready) TryRevealGameTrailer();
    }

    private void TryRevealGameTrailer()
    {
        if (_closed || _gameTrailerRevealed || !_gameTrailerReady || !_gameTrailerDelayElapsed || !GamePageActive) return;
        if (_gameSlot is not { } slot || _detailTrailerHost is not { Child: not null } host || _gameIdentity is not { } identity) return;
        _gameTrailerRevealed = true;
        var meta = _gameMetaTitle;
        void Settle()
        {
            slot.BeginAnimation(HeightProperty, null);
            slot.Height = _gameVideoHeight;
            identity.Visibility = Visibility.Collapsed;
            identity.BeginAnimation(OpacityProperty, null);
            host.BeginAnimation(OpacityProperty, null);
            host.Opacity = 1;
            if (host.RenderTransform is ScaleTransform scale)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = scale.ScaleY = 1;
            }
            if (meta is not null)
            {
                meta.BeginAnimation(OpacityProperty, null);
                meta.Visibility = Visibility.Visible;
                meta.Opacity = 1;
            }
        }
        if (!MotionEnabled) { Settle(); return; }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(GameTrailerRevealMilliseconds);
        var grow = new DoubleAnimation(slot.Height, _gameVideoHeight, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        grow.Completed += (_, _) => { if (_gameTrailerRevealed && ReferenceEquals(_gameSlot, slot)) Settle(); };
        slot.BeginAnimation(HeightProperty, grow);
        identity.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240))
            { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300))
            { BeginTime = TimeSpan.FromMilliseconds(110), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        if (host.RenderTransform is ScaleTransform grown)
        {
            var scaleUp = new DoubleAnimation(.96, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
            grown.BeginAnimation(ScaleTransform.ScaleXProperty, scaleUp);
            grown.BeginAnimation(ScaleTransform.ScaleYProperty, scaleUp.Clone());
        }
        if (meta is not null)
        {
            meta.Visibility = Visibility.Visible;
            meta.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
                { BeginTime = TimeSpan.FromMilliseconds(180), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        }
    }
}
