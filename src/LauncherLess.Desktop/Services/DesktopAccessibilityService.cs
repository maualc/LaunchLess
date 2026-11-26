using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace LauncherLess.Desktop.Services;

internal static class DesktopAccessibilityService
{
    private sealed record Baseline(double? FontSize, FontWeight? FontWeight, Style? FocusStyle);
    private sealed class Settings
    {
        public int TextScale { get; set; } = 100;
        public bool Bold { get; set; }
        public bool StrongFocus { get; set; }
        public bool LayoutScanQueued { get; set; }
    }

    private static readonly ConditionalWeakTable<FrameworkElement, Baseline> Baselines = new();
    private static readonly ConditionalWeakTable<Window, Settings> RootSettings = new();
    private static readonly Style StrongFocusStyle = CreateStrongFocusStyle();
    private static bool _windowHandlerRegistered;

    public static void Apply(Window root, int textScale, bool bold, bool strongFocus)
    {
        if (!_windowHandlerRegistered)
        {
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(SecondaryWindowLoaded));
            EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent, new RoutedEventHandler(ElementLoaded));
            _windowHandlerRegistered = true;
        }
        var settings = RootSettings.GetValue(root, window =>
        {
            var created = new Settings();
            EventHandler? handler = null;
            handler = (_, _) => ScheduleNewElements(window, created);
            window.LayoutUpdated += handler;
            window.Closed += (_, _) => window.LayoutUpdated -= handler;
            return created;
        });
        settings.TextScale = Math.Clamp(textScale, 75, 150);
        settings.Bold = bold;
        settings.StrongFocus = strongFocus;
        foreach (var element in Enumerate(root).OfType<FrameworkElement>())
            ApplyElement(element, settings);
        if (Application.Current is { } app)
            foreach (var child in app.Windows.OfType<Window>().Where(window => window.Owner == root).ToArray())
                Apply(child, settings.TextScale, settings.Bold, settings.StrongFocus);
    }

    internal static void ApplyToSecondaryWindow(Window window, Window? owner)
    {
        for (var current = owner; current is not null; current = current.Owner)
            if (RootSettings.TryGetValue(current, out var settings))
            {
                Apply(window, settings.TextScale, settings.Bold, settings.StrongFocus);
                return;
            }
    }

    private static void SecondaryWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window && ReferenceEquals(e.OriginalSource, window) && window.Owner is { } owner)
        {
            ApplyToSecondaryWindow(window, owner);
            DialogWindowAppearance.Apply(window);
        }
    }

    private static void ElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && ReferenceEquals(e.OriginalSource, element)
            && Window.GetWindow(element) is { } root && RootSettings.TryGetValue(root, out var settings))
            ApplyElement(element, settings);
    }

    private static void ScheduleNewElements(Window window, Settings settings)
    {
        if (window is MainWindow || settings.LayoutScanQueued || !window.IsLoaded) return;
        settings.LayoutScanQueued = true;
        _ = window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            settings.LayoutScanQueued = false;
            if (!window.IsLoaded) return;
            foreach (var element in Enumerate(window).OfType<FrameworkElement>())
                if (!Baselines.TryGetValue(element, out _)) ApplyElement(element, settings);
        }));
    }

    private static void ApplyElement(FrameworkElement element, Settings settings)
    {
        var sizeProperty = element switch { TextBlock => TextBlock.FontSizeProperty, Control => Control.FontSizeProperty, _ => null };
        var weightProperty = element switch { TextBlock => TextBlock.FontWeightProperty, Control => Control.FontWeightProperty, _ => null };
        var size = sizeProperty is not null && OwnsFontValue(element, sizeProperty) ? element.GetValue(sizeProperty) as double? : null;
        var weight = weightProperty is not null && OwnsFontValue(element, weightProperty) ? element.GetValue(weightProperty) as FontWeight? : null;
        var baseline = Baselines.GetValue(element, _ => new Baseline(size, weight, element is Control control ? control.FocusVisualStyle : null));
        if (baseline.FontSize is { } baseSize && sizeProperty is not null
            && !Equals(element.GetValue(sizeProperty), baseSize * (settings.TextScale / 100d)))
            element.SetCurrentValue(sizeProperty, baseSize * (settings.TextScale / 100d));
        if (baseline.FontWeight is { } baseWeight && weightProperty is not null)
        {
            var desired = settings.Bold && baseWeight.ToOpenTypeWeight() < FontWeights.SemiBold.ToOpenTypeWeight() ? FontWeights.SemiBold : baseWeight;
            if (!Equals(element.GetValue(weightProperty), desired)) element.SetCurrentValue(weightProperty, desired);
        }
        if (element is Control target and not Window and not ScrollViewer and not TabControl
            and not Microsoft.Web.WebView2.Wpf.WebView2CompositionControl)
        {
            var desiredFocus = settings.StrongFocus ? StrongFocusStyle : baseline.FocusStyle;
            if (!ReferenceEquals(target.FocusVisualStyle, desiredFocus)) target.SetCurrentValue(Control.FocusVisualStyleProperty, desiredFocus);
        }
    }

    private static Style CreateStrongFocusStyle()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        border.SetValue(Border.BorderThicknessProperty, new Thickness(3));
        border.SetValue(Border.MarginProperty, new Thickness(-3));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(UIElement.IsHitTestVisibleProperty, false);
        var template = new ControlTemplate(typeof(Control)) { VisualTree = border };
        var style = new Style(typeof(Control));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static bool OwnsFontValue(FrameworkElement element, DependencyProperty property)
    {
        if (System.Windows.Data.BindingOperations.IsDataBound(element, property)) return false;
        var source = DependencyPropertyHelper.GetValueSource(element, property).BaseValueSource;
        return element is Window || source is BaseValueSource.Local or BaseValueSource.Style or BaseValueSource.StyleTrigger
            or BaseValueSource.DefaultStyle or BaseValueSource.DefaultStyleTrigger;
    }

    private static IEnumerable<DependencyObject> Enumerate(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>();
        var seen = new HashSet<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current)) continue;
            yield return current;
            try { foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>()) queue.Enqueue(child); }
            catch (InvalidOperationException) { }
            if (current is not Visual and not System.Windows.Media.Media3D.Visual3D) continue;
            int count;
            try { count = VisualTreeHelper.GetChildrenCount(current); }
            catch (InvalidOperationException) { continue; }
            for (var index = 0; index < count; index++) queue.Enqueue(VisualTreeHelper.GetChild(current, index));
        }
    }
}
