using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LauncherLess.Desktop.Presentation;

public static class LoadingRotation
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.RegisterAttached(
        "IsActive", typeof(bool), typeof(LoadingRotation), new PropertyMetadata(false, OnIsActiveChanged));

    public static bool GetIsActive(FrameworkElement element) => (bool)element.GetValue(IsActiveProperty);

    public static void SetIsActive(FrameworkElement element, bool value) => element.SetValue(IsActiveProperty, value);

    private static void OnIsActiveChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement icon) return;

        if ((bool)args.NewValue)
        {
            icon.IsVisibleChanged += OnVisibilityChanged;
            if (icon.IsVisible) Start(icon);
        }
        else
        {
            icon.IsVisibleChanged -= OnVisibilityChanged;
            Stop(icon);
        }
    }

    private static void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        var icon = (FrameworkElement)sender;
        if (icon.IsVisible) Start(icon);
        else Stop(icon);
    }

    private static void Start(FrameworkElement icon)
    {
        icon.RenderTransformOrigin = new Point(0.5, 0.5);
        var rotation = new RotateTransform();
        icon.RenderTransform = rotation;
        rotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(1)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        });
    }

    private static void Stop(FrameworkElement icon)
    {
        if (icon.RenderTransform is RotateTransform rotation)
            rotation.BeginAnimation(RotateTransform.AngleProperty, null);
    }
}
