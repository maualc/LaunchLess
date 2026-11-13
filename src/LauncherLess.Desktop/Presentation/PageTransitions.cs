using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LauncherLess.Desktop.Presentation;

internal static class PageTransitions
{
    internal const int ExitMilliseconds = 240;
    internal const int EntranceMilliseconds = 320;
    internal const double Travel = 90;
    private sealed class TransitionState { public int Generation; public TranslateTransform Shift = new(); }
    private static readonly ConditionalWeakTable<UIElement, TransitionState> States = new();

    public static void Reset(UIElement surface)
    {
        var state = States.GetOrCreateValue(surface);
        ++state.Generation;
        surface.BeginAnimation(UIElement.OpacityProperty, null);
        state.Shift.BeginAnimation(TranslateTransform.XProperty, null);
        state.Shift.X = 0;
        surface.Opacity = 1;
    }

    public static void Reveal(UIElement surface, bool enabled, int direction = 1, Action? completed = null)
        => Play(surface, enabled, direction * Travel, 0, 0, 1, EntranceMilliseconds, completed);

    public static void Exit(UIElement surface, bool enabled, int direction, Action completed)
        => Play(surface, enabled, 0, -direction * Travel, surface.Opacity, 0, ExitMilliseconds, completed);

    private static void Play(UIElement surface, bool enabled, double fromX, double toX,
        double fromOpacity, double toOpacity, int milliseconds, Action? completed)
    {
        Reset(surface);
        var state = States.GetOrCreateValue(surface);
        var generation = state.Generation;
        if (!enabled || !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast)
        {
            surface.Opacity = toOpacity;
            completed?.Invoke();
            return;
        }
        surface.RenderTransform = state.Shift;
        surface.Opacity = toOpacity;
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var fade = new DoubleAnimation(fromOpacity, toOpacity, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) =>
        {
            if (state.Generation != generation) return;
            surface.BeginAnimation(UIElement.OpacityProperty, null);
            state.Shift.BeginAnimation(TranslateTransform.XProperty, null);
            state.Shift.X = 0;
            completed?.Invoke();
        };
        state.Shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, toX, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
        surface.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}
