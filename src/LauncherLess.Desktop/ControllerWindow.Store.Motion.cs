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
        if (Math.Abs((double)viewer.GetAnimationBaseValue(property) - target) < .1) return;
        var current = horizontal ? viewer.HorizontalOffset : viewer.VerticalOffset;
        viewer.BeginAnimation(property, null);
        viewer.SetValue(property, target);
        if (!MotionEnabled) return;
        viewer.BeginAnimation(property, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
        });
    }
}
