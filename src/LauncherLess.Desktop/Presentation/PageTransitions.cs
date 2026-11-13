using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Animation;

namespace LauncherLess.Desktop.Presentation;

internal static class PageTransitions
{
    private sealed class TransitionState { public int Generation; }
    private static readonly ConditionalWeakTable<UIElement, TransitionState> States = new();
    public static void Reveal(UIElement surface, bool enabled)
    {
        var state = States.GetOrCreateValue(surface);
        var generation = ++state.Generation;
        surface.BeginAnimation(UIElement.OpacityProperty, null);
        surface.Opacity = 1;
        if (!enabled || !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast) return;
        var animation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        animation.Completed += (_, _) =>
        {
            if (state.Generation == generation) surface.BeginAnimation(UIElement.OpacityProperty, null);
        };
        surface.BeginAnimation(UIElement.OpacityProperty, animation);
    }
}
