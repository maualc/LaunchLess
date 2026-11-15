using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

// The trailer of the page of a game does not play in a box of its own: a few seconds after the page has opened, once it has
// something to show, it takes the place of the title in the top-left corner, small, and the page below makes room for it.
// When it is over the title or the cover comes back, and after a while the trailer plays once more.
public sealed partial class ControllerWindow
{
    private const int GameTrailerDelayMilliseconds = 3000;
    private const int GameTrailerRevealMilliseconds = 400;
    private const int GameTrailerReplayDelayMilliseconds = 30000;
    private const int GameTrailerRetryMilliseconds = 5000;

    private readonly DispatcherTimer _gameTrailerTimer = new() { Interval = TimeSpan.FromMilliseconds(GameTrailerDelayMilliseconds) };
    private readonly DispatcherTimer _gameTrailerReplayTimer = new();
    private bool _gameTrailerTimerWired, _gameTrailerReplayTimerWired;
    private Grid? _gameSlot;
    private FrameworkElement? _gameIdentity;
    private TextBlock? _gameMetaTitle;
    private double _gameVideoHeight, _gameIdentityHeight;
    private bool _gameTrailerReady, _gameTrailerDelayElapsed, _gameTrailerRevealed;
    // identifies the last change between the title and the trailer, so that the end of an older one does not settle a newer one
    private int _gameTrailerSwap;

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
        StopGameTrailerTimers();
        _gameTrailerReady = false;
        _gameTrailerDelayElapsed = false;
        _gameTrailerRevealed = false;
        _gameTrailerTimer.Start();
    }

    private void StopGameTrailerTimers()
    {
        _gameTrailerTimer.Stop();
        _gameTrailerReplayTimer.Stop();
    }

    // The trailer has put its first picture in the corner box (or the embedded player has started), or it is over or gone.
    private void NoteGameTrailerReady(bool ready)
    {
        if (!GamePageActive) return;
        _gameTrailerReady = ready;
        if (ready) TryRevealGameTrailer();
        else if (_gameTrailerRevealed) ReturnToGameIdentity();
    }

    private void TryRevealGameTrailer()
    {
        if (_closed || _gameTrailerRevealed || !_gameTrailerReady || !_gameTrailerDelayElapsed || !GamePageActive) return;
        if (_gameSlot is not { } slot || _detailTrailerHost is not { Child: not null } host || _gameIdentity is not { } identity) return;
        _gameTrailerRevealed = true;
        _gameTrailerReplayTimer.Stop();
        var swap = ++_gameTrailerSwap;
        var meta = _gameMetaTitle;
        void Settle()
        {
            if (swap != _gameTrailerSwap || !ReferenceEquals(_gameSlot, slot)) return;
            slot.BeginAnimation(HeightProperty, null);
            slot.Height = _gameVideoHeight;
            identity.Visibility = Visibility.Collapsed;
            identity.BeginAnimation(OpacityProperty, null);
            host.BeginAnimation(OpacityProperty, null);
            host.Opacity = 1;
            SetGameTrailerScale(host, 1);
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
        grow.Completed += (_, _) => Settle();
        slot.BeginAnimation(HeightProperty, grow);
        identity.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240))
            { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300))
            { BeginTime = TimeSpan.FromMilliseconds(110), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        AnimateGameTrailerScale(host, .96, 1, duration, ease);
        if (meta is not null)
        {
            // An animation that waits does not paint its first value while it does: the base value has to be the hidden one.
            meta.Opacity = 0;
            meta.Visibility = Visibility.Visible;
            meta.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
                { BeginTime = TimeSpan.FromMilliseconds(180), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        }
    }

    // The trailer is over, or has been taken away: the title or the cover comes back into the corner and the page closes up
    // again. The player is let go once nothing shows it, and the trailer plays again after a while.
    private void ReturnToGameIdentity()
    {
        if (_gameSlot is not { } slot || _detailTrailerHost is not { } host || _gameIdentity is not { } identity) return;
        _gameTrailerRevealed = false;
        var swap = ++_gameTrailerSwap;
        var meta = _gameMetaTitle;
        void Settle()
        {
            if (swap != _gameTrailerSwap || !ReferenceEquals(_gameSlot, slot)) return;
            slot.BeginAnimation(HeightProperty, null);
            slot.Height = _gameIdentityHeight;
            identity.BeginAnimation(OpacityProperty, null);
            identity.Opacity = 1;
            identity.Visibility = Visibility.Visible;
            host.BeginAnimation(OpacityProperty, null);
            host.Opacity = 0;
            SetGameTrailerScale(host, .96);
            if (meta is not null)
            {
                meta.BeginAnimation(OpacityProperty, null);
                meta.Visibility = Visibility.Collapsed;
                meta.Opacity = 1;
            }
            CancelSteamTrailerPreview(stopAnyTrailer: true);
            ArmGameTrailerReplay(GameTrailerReplayDelayMilliseconds);
        }
        if (!MotionEnabled) { Settle(); return; }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(GameTrailerRevealMilliseconds);
        var shrink = new DoubleAnimation(slot.Height, _gameIdentityHeight, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        shrink.Completed += (_, _) => Settle();
        slot.BeginAnimation(HeightProperty, shrink);
        host.BeginAnimation(OpacityProperty, new DoubleAnimation(host.Opacity, 0, TimeSpan.FromMilliseconds(240))
            { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        AnimateGameTrailerScale(host, 1, .96, duration, ease);
        // the identity waits hidden (its base value) until its fade-in starts
        identity.BeginAnimation(OpacityProperty, null);
        identity.Opacity = 0;
        identity.Visibility = Visibility.Visible;
        identity.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300))
            { BeginTime = TimeSpan.FromMilliseconds(140), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        if (meta is not null)
            meta.BeginAnimation(OpacityProperty, new DoubleAnimation(meta.Opacity, 0, TimeSpan.FromMilliseconds(180))
                { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
    }

    private static void SetGameTrailerScale(Border host, double scale)
    {
        if (host.RenderTransform is not ScaleTransform transform) return;
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        transform.ScaleX = transform.ScaleY = scale;
    }

    private static void AnimateGameTrailerScale(Border host, double from, double to, TimeSpan duration, IEasingFunction ease)
    {
        if (host.RenderTransform is not ScaleTransform transform) return;
        var animation = new DoubleAnimation(from, to, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, animation.Clone());
    }

    private void ArmGameTrailerReplay(int milliseconds)
    {
        if (!_gameTrailerReplayTimerWired)
        {
            _gameTrailerReplayTimerWired = true;
            _gameTrailerReplayTimer.Tick += (_, _) => ReplayGameTrailer();
        }
        _gameTrailerReplayTimer.Stop();
        _gameTrailerReplayTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _gameTrailerReplayTimer.Start();
    }

    // The title has been back for a while: the trailer plays again, and takes the corner when it has its first picture.
    private void ReplayGameTrailer()
    {
        _gameTrailerReplayTimer.Stop();
        if (_closed || !GamePageActive || _detail is not { } game || _gameTrailerRevealed) return;
        // not while a popup or the viewer has the screen, or the window is out of sight
        if (_modal is not null || !IsVisible || WindowState == WindowState.Minimized)
        {
            ArmGameTrailerReplay(GameTrailerRetryMilliseconds);
            return;
        }
        ScheduleSteamTrailerPreview(game, GetGameActionCopies(game).FirstOrDefault(copy => copy.Id == _detailPlayCopyId));
    }
}
