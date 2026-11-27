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
            icon.IsVisibleChanged += OnStateChanged;
            icon.Loaded += OnLoadedChanged;
            icon.Unloaded += OnUnloadedChanged;
            AttachHostWindow(icon);
            Update(icon);
        }
        else
        {
            icon.IsVisibleChanged -= OnStateChanged;
            icon.Loaded -= OnLoadedChanged;
            icon.Unloaded -= OnUnloadedChanged;
            DetachHostWindow(icon);
            Stop(icon);
        }
    }

    private static readonly DependencyProperty HostWindowProperty = DependencyProperty.RegisterAttached(
        "HostWindow", typeof(Window), typeof(LoadingRotation), new PropertyMetadata(null));

    private static readonly DependencyProperty HostHandlerProperty = DependencyProperty.RegisterAttached(
        "HostHandler", typeof(EventHandler), typeof(LoadingRotation), new PropertyMetadata(null));

    private static void AttachHostWindow(FrameworkElement icon)
    {
        var window = Window.GetWindow(icon);
        if (ReferenceEquals(icon.GetValue(HostWindowProperty), window)) return;
        DetachHostWindow(icon);
        if (window is null) return;
        EventHandler handler = (_, _) => Update(icon);
        window.StateChanged += handler;
        icon.SetValue(HostWindowProperty, window);
        icon.SetValue(HostHandlerProperty, handler);
    }

    private static void DetachHostWindow(FrameworkElement icon)
    {
        if (icon.GetValue(HostWindowProperty) is Window window && icon.GetValue(HostHandlerProperty) is EventHandler handler)
            window.StateChanged -= handler;
        icon.ClearValue(HostWindowProperty);
        icon.ClearValue(HostHandlerProperty);
    }

    private static void OnStateChanged(object sender, DependencyPropertyChangedEventArgs args) => Update((FrameworkElement)sender);
    private static void OnLoadedChanged(object sender, RoutedEventArgs args)
    {
        var icon = (FrameworkElement)sender;
        AttachHostWindow(icon);
        Update(icon);
    }
    private static void OnUnloadedChanged(object sender, RoutedEventArgs args)
    {
        var icon = (FrameworkElement)sender;
        DetachHostWindow(icon);
        Stop(icon);
    }

    private static void Update(FrameworkElement icon)
    {
        var window = icon.GetValue(HostWindowProperty) as Window ?? Window.GetWindow(icon);
        var drawable = GetIsActive(icon) && icon.IsVisible && (window is null || window.IsVisible && window.WindowState != WindowState.Minimized);
        if (drawable) Start(icon);
        else Stop(icon);
    }

    private static void Start(FrameworkElement icon)
    {
        if (icon.RenderTransform is RotateTransform existing && existing.HasAnimatedProperties) return;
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
