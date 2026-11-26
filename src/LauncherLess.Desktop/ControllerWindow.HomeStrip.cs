using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LauncherLess.Desktop;

// Console Home: while the focus is in the screenshots row the game rail fades away and everything under it
// glides up into the freed space; leaving the row brings the rail back from above.
public sealed partial class ControllerWindow
{
    private const int HomeStripFadeOutMilliseconds = 200;
    private const int HomeStripFadeInMilliseconds = 280;
    private const int HomeStripGlideMilliseconds = 320;
    private const int HomeStripGlideDelayMilliseconds = 50;
    private const double HomeStripEntryRise = 28;

    // The title block, the screenshots row and the news band share one transform so they move as a single page.
    private readonly TranslateTransform _homeLowerShift = new();
    private readonly TranslateTransform _homeStripShift = new();
    private bool _homeStripHidden;
    private bool _homeStripFollowActive;
    private long _homeStripFollowUntil;

    private void ResetHomeStrip()
    {
        _homeStripHidden = false;
        StopHomeStripFollow();
        if (_homeGamesScrollViewer is { } strip)
        {
            strip.BeginAnimation(UIElement.OpacityProperty, null);
            strip.Opacity = 1;
            strip.IsHitTestVisible = true;
        }
        foreach (var shift in new[] { _homeLowerShift, _homeStripShift })
        {
            shift.BeginAnimation(TranslateTransform.YProperty, null);
            shift.Y = 0;
        }
    }

    private bool _preservingHomeScreenshotFocus;

    private void UpdateHomeStripForFocus(FrameworkElement focused)
    {
        if (_preservingHomeScreenshotFocus || _screen != "Inicio" || _detail is not null || _modal is not null || _homeGamesScrollViewer is null) return;
        SetHomeStripHidden(_homeScreenshotCards.Contains(focused));
    }

    private void SetHomeStripHidden(bool hidden)
    {
        if (_homeStripHidden == hidden || _homeGamesScrollViewer is not { } strip) return;
        _homeStripHidden = hidden;
        var glide = hidden ? -Math.Max(0, strip.ActualHeight) : 0;
        strip.IsHitTestVisible = !hidden;
        var motion = MotionEnabled && strip.IsLoaded;
        var from = _homeLowerShift.Y;

        strip.BeginAnimation(UIElement.OpacityProperty, null);
        _homeLowerShift.BeginAnimation(TranslateTransform.YProperty, null);
        _homeStripShift.BeginAnimation(TranslateTransform.YProperty, null);
        _homeLowerShift.Y = glide;
        strip.Opacity = hidden ? 0 : 1;
        _homeStripShift.Y = 0;
        if (!motion) { StopHomeStripFollow(); return; }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        strip.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(hidden ? 1 : 0, hidden ? 0 : 1,
            TimeSpan.FromMilliseconds(hidden ? HomeStripFadeOutMilliseconds : HomeStripFadeInMilliseconds))
        { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        if (!hidden)
            _homeStripShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-HomeStripEntryRise, 0,
                TimeSpan.FromMilliseconds(HomeStripFadeInMilliseconds)) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        var lowerGlide = CreateHomeStripGlide(from, glide, hidden ? HomeStripGlideDelayMilliseconds : 0, ease);
        lowerGlide.Completed += (_, _) => ScheduleConsoleFocusUpdate();
        _homeLowerShift.BeginAnimation(TranslateTransform.YProperty, lowerGlide);
        BeginHomeStripFollow(HomeStripGlideMilliseconds + HomeStripGlideDelayMilliseconds);
    }

    // The shift already holds its final value (the animation reverts to it when it ends). WPF does not paint an animation's
    // first value while it waits for its BeginTime, so a delayed animation would show the page at the end of the glide for
    // those milliseconds and then snap back to the start. The wait is a held key frame instead: the page stays where it was.
    private static DoubleAnimationUsingKeyFrames CreateHomeStripGlide(double from, double to, int delayMilliseconds, IEasingFunction ease)
    {
        var glide = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        glide.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (delayMilliseconds > 0)
            glide.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delayMilliseconds))));
        glide.KeyFrames.Add(new EasingDoubleKeyFrame(to,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delayMilliseconds + HomeStripGlideMilliseconds)), ease));
        return glide;
    }

    // The focus frame sits on its own layer, so it has to follow the row while the page glides.
    private void BeginHomeStripFollow(int milliseconds)
    {
        _homeStripFollowUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * milliseconds / 1000;
        if (_homeStripFollowActive) return;
        _homeStripFollowActive = true;
        CompositionTarget.Rendering += HomeStripFollow_Rendering;
    }

    private void HomeStripFollow_Rendering(object? sender, EventArgs e)
    {
        if (_closed || _screen != "Inicio") { StopHomeStripFollow(); return; }
        UpdateConsoleFocus(animateTransition: false);
        if (Stopwatch.GetTimestamp() >= _homeStripFollowUntil) StopHomeStripFollow();
    }

    private void StopHomeStripFollow()
    {
        if (!_homeStripFollowActive) return;
        CompositionTarget.Rendering -= HomeStripFollow_Rendering;
        _homeStripFollowActive = false;
    }
}
