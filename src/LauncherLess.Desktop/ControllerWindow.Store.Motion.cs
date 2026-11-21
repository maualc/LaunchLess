using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private static void CancelOfferScroll(ScrollViewer viewer)
    {
        var horizontal = viewer.HorizontalOffset;
        var vertical = viewer.VerticalOffset;
        viewer.BeginAnimation(OfferHorizontalOffsetProperty, null);
        viewer.BeginAnimation(OfferVerticalOffsetProperty, null);
        viewer.SetValue(OfferHorizontalOffsetProperty, horizontal);
        viewer.SetValue(OfferVerticalOffsetProperty, vertical);
    }
    private static readonly DependencyProperty OfferHorizontalOffsetProperty = DependencyProperty.RegisterAttached(
        "OfferHorizontalOffset", typeof(double), typeof(ControllerWindow), new PropertyMetadata(0d,
            (owner, args) => ((ScrollViewer)owner).ScrollToHorizontalOffset((double)args.NewValue)));
    private static readonly DependencyProperty OfferVerticalOffsetProperty = DependencyProperty.RegisterAttached(
        "OfferVerticalOffset", typeof(double), typeof(ControllerWindow), new PropertyMetadata(0d,
            (owner, args) => ((ScrollViewer)owner).ScrollToVerticalOffset((double)args.NewValue)));

    private void AnimateOfferScroll(ScrollViewer viewer, double target, bool horizontal)
    {
        var property = horizontal ? OfferHorizontalOffsetProperty : OfferVerticalOffsetProperty;
        target = Math.Clamp(target, 0, horizontal ? viewer.ScrollableWidth : viewer.ScrollableHeight);
        var current = horizontal ? viewer.HorizontalOffset : viewer.VerticalOffset;
        // The stored target goes stale when the view is scrolled another way (a page rebuilt at the top, the wheel): skip
        // only while the view is already there or still gliding towards that same target.
        var stored = (double)viewer.GetAnimationBaseValue(property);
        var gliding = Math.Abs((double)viewer.GetValue(property) - stored) >= .1;
        if (Math.Abs(stored - target) < .1 && (gliding || Math.Abs(current - target) < .1)) return;
        viewer.BeginAnimation(property, null);
        viewer.SetValue(property, target);
        if (!MotionEnabled) return;
        viewer.BeginAnimation(property, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
        });
    }
}
