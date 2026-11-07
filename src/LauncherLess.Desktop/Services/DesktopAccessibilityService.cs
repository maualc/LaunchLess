using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LauncherLess.Desktop.Services;

internal static class DesktopAccessibilityService
{
    private sealed record Baseline(double? FontSize, FontWeight? FontWeight, Style? FocusStyle);
    private sealed class Settings
    {
        public int TextScale { get; set; } = 100;
        public bool Bold { get; set; }
        public bool StrongFocus { get; set; }
    }

    private static readonly ConditionalWeakTable<FrameworkElement, Baseline> Baselines = new();
    private static readonly ConditionalWeakTable<Window, Settings> RootSettings = new();
    private static readonly Style StrongFocusStyle = CreateStrongFocusStyle();

    public static void Apply(Window root, int textScale, bool bold, bool strongFocus)
    {
        var settings = RootSettings.GetValue(root, window =>
        {
            window.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler(ElementLoaded), true);
            return new Settings();
        });
        settings.TextScale = Math.Clamp(textScale, 100, 150);
        settings.Bold = bold;
        settings.StrongFocus = strongFocus;
        foreach (var element in Enumerate(root).OfType<FrameworkElement>())
            ApplyElement(element, settings);
    }

    private static void ElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window root && e.OriginalSource is FrameworkElement element && RootSettings.TryGetValue(root, out var settings))
            ApplyElement(element, settings);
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
        if (element is Control target)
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
